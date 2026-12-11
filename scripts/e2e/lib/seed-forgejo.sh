#!/usr/bin/env bash
# Seeding of Forgejo: accounts, tokens, the organization acme, its repositories and pull requests. Every step checks
# what exists first, so a second run against the same Forgejo changes nothing. Sourced by hub-env.sh.

FJ_ADMIN_USER="e2e-admin"
FJ_SERVICE_USER="propr-service"
FJ_ALICE_USER="alice"
FJ_BOB_USER="bob"
FJ_ORG="acme"
FJ_TOKEN_NAME="hub-e2e"

# Scopes of the token of a ProPR client connection: repository and issue access to review and comment, the user for
# the verification of the connection, the organization for discovery.
FJ_SERVICE_SCOPES="write:repository,write:issue,read:user,read:organization"
# Scopes of the personal tokens of alice and bob: enough to open pull requests, comment, review and discover.
FJ_PERSON_SCOPES="write:repository,write:issue,read:user,read:organization"

fj_cli() {
  podman exec "$FORGEJO_CONTAINER" forgejo "$@"
}

# Forgejo API request as the administrator, with basic authentication.
fj() {
  local method="$1" path="$2" body="${3:-}" args
  args=(-u "$FJ_ADMIN_USER:$(env_get FORGEJO_ADMIN_PASSWORD)" -H 'Accept: application/json')
  [ -z "$body" ] || args+=(-H 'Content-Type: application/json' --data "$body")
  http_request "$method" "$FORGEJO_URL/api/v1$path" "${args[@]}"
}

# Forgejo API request with an access token.
fj_token() {
  local token="$1" method="$2" path="$3" body="${4:-}" args
  args=(-H "Authorization: token $token" -H 'Accept: application/json')
  [ -z "$body" ] || args+=(-H 'Content-Type: application/json' --data "$body")
  http_request "$method" "$FORGEJO_URL/api/v1$path" "${args[@]}"
}

# --- Accounts and tokens -----------------------------------------------------------------------------------------

ensure_forgejo_admin() {
  local password
  password="$(env_secret FORGEJO_ADMIN_PASSWORD)"
  env_set FORGEJO_ADMIN_USER "$FJ_ADMIN_USER"
  fj GET /user
  if [ "$HTTP_STATUS" = "200" ]; then
    return 0
  fi
  log "Creating the Forgejo administrator $FJ_ADMIN_USER"
  fj_cli admin user create --admin --username "$FJ_ADMIN_USER" --password "$password" \
    --email "$FJ_ADMIN_USER@example.com" --must-change-password=false >/dev/null
  fj GET /user
  expect_status "Forgejo sign-in of $FJ_ADMIN_USER" 200
}

# ensure_forgejo_user <login> <full name> <env key prefix>
ensure_forgejo_user() {
  local login="$1" full_name="$2" prefix="$3" password body
  password="$(env_secret "${prefix}_PASSWORD")"
  env_set "${prefix}_USER" "$login"
  fj GET "/users/$login"
  if [ "$HTTP_STATUS" = "200" ]; then
    return 0
  fi
  log "Creating the Forgejo account $login"
  body="$(jq -n --arg u "$login" --arg n "$full_name" --arg p "$password" \
    '{username: $u, full_name: $n, email: ($u + "@example.com"), password: $p, must_change_password: false,
      visibility: "public"}')"
  fj POST /admin/users "$body"
  expect_status "Creating the Forgejo account $login" 201
}

# forgejo_token_has_scopes <login> <password> <token> <scopes>: true when the account's token of the name FJ_TOKEN_NAME
# is the given token and carries every scope in the comma-separated list. Forgejo lists the scopes of each token and the
# last eight characters of its value. It stores the scopes in a normalized form, in which a write scope replaces the read
# scope of the same category and "all" replaces every scope.
forgejo_token_has_scopes() {
  local login="$1" password="$2" token="$3" scopes="$4"
  http_request GET "$FORGEJO_URL/api/v1/users/$login/tokens" -u "$login:$password" -H 'Accept: application/json'
  [ "$HTTP_STATUS" = "200" ] || return 1
  jq -e --arg name "$FJ_TOKEN_NAME" --arg last "${token: -8}" --arg required "$scopes" '
    ([.[] | select(.name == $name and .token_last_eight == $last)][0].scopes // null) as $have
    | $have != null
      and ($required | split(",") | all(. as $scope
        | any($have[]; . == $scope or . == "all"
            or (($scope | startswith("read:")) and . == ("write:" + ($scope | ltrimstr("read:")))))))' \
    <<< "$HTTP_BODY" >/dev/null
}

# ensure_forgejo_token <login> <env key prefix> <scopes>: keeps a stored token that still authenticates the account and
# carries the scopes, otherwise replaces the token of the same name.
ensure_forgejo_token() {
  local login="$1" prefix="$2" scopes="$3" token
  token="$(env_get "${prefix}_TOKEN")"
  if [ -n "$token" ]; then
    fj_token "$token" GET /user
    if [ "$HTTP_STATUS" = "200" ] && [ "$(jq -r '.login' <<< "$HTTP_BODY")" = "$login" ] \
      && forgejo_token_has_scopes "$login" "$(env_get "${prefix}_PASSWORD")" "$token" "$scopes"; then
      return 0
    fi
    log "The stored token of $login lacks the scopes $scopes or no longer authenticates the account"
  fi
  http_request DELETE "$FORGEJO_URL/api/v1/users/$login/tokens/$FJ_TOKEN_NAME" \
    -u "$login:$(env_get "${prefix}_PASSWORD")"
  log "Creating the access token of $login with the scopes $scopes"
  token="$(fj_cli admin user generate-access-token --username "$login" --token-name "$FJ_TOKEN_NAME" \
    --scopes "$scopes" --raw | tr -d '[:space:]')"
  [ -n "$token" ] || die "Forgejo returned no access token for $login."
  env_set "${prefix}_TOKEN" "$token"
  env_set "${prefix}_TOKEN_SCOPES" "$scopes"
}

# --- Organization, teams, repositories ---------------------------------------------------------------------------

ensure_org() {
  fj GET "/orgs/$FJ_ORG"
  [ "$HTTP_STATUS" = "200" ] && return 0
  log "Creating the Forgejo organization $FJ_ORG"
  fj POST /orgs '{"username":"acme","full_name":"Acme Corp","visibility":"public"}'
  expect_status "Creating the organization $FJ_ORG" 201
}

# ensure_team <name> <description> <member>...: a team with write access to every repository of the organization.
ensure_team() {
  local name="$1" description="$2" team_id body member
  shift 2
  fj GET "/orgs/$FJ_ORG/teams?limit=50"
  expect_status "Listing the teams of $FJ_ORG" 200
  team_id="$(jq -r --arg n "$name" '.[] | select(.name == $n) | .id' <<< "$HTTP_BODY" | head -n 1)"
  if [ -z "$team_id" ]; then
    log "Creating the team $FJ_ORG/$name"
    body="$(jq -n --arg n "$name" --arg d "$description" \
      '{name: $n, description: $d, permission: "write", includes_all_repositories: true, can_create_org_repo: false,
        units: ["repo.code", "repo.issues", "repo.pulls", "repo.releases", "repo.wiki"],
        units_map: {"repo.code": "write", "repo.issues": "write", "repo.pulls": "write", "repo.releases": "write",
                    "repo.wiki": "write"}}')"
    fj POST "/orgs/$FJ_ORG/teams" "$body"
    expect_status "Creating the team $name" 201
    team_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  fi
  for member in "$@"; do
    fj PUT "/teams/$team_id/members/$member"
    expect_status "Adding $member to the team $name" 204 200
  done
}

# ensure_repo <name> <description>
ensure_repo() {
  local name="$1" description="$2" body
  fj GET "/repos/$FJ_ORG/$name"
  [ "$HTTP_STATUS" = "200" ] && return 0
  log "Creating the repository $FJ_ORG/$name"
  body="$(jq -n --arg n "$name" --arg d "$description" \
    '{name: $n, description: $d, private: true, auto_init: false, default_branch: "main"}')"
  fj POST "/orgs/$FJ_ORG/repos" "$body"
  expect_status "Creating the repository $FJ_ORG/$name" 201
}

repo_is_empty() {
  fj GET "/repos/$FJ_ORG/$1"
  expect_status "Reading the repository $FJ_ORG/$1" 200
  [ "$(jq -r '.empty' <<< "$HTTP_BODY")" = "true" ]
}

# --- Repository content ------------------------------------------------------------------------------------------

# commit_as <work dir> <login> <full name> <message>: commits every change of the work tree as that account.
commit_as() {
  local dir="$1" login="$2" full_name="$3" message="$4"
  clean_git -C "$dir" add -A
  clean_git -C "$dir" -c "user.name=$full_name" -c "user.email=$login@example.com" commit -q -m "$message"
}

# The credential of the push goes into the configuration of the work directory, which only the owner can read and
# which the seed deletes after the push, and not onto the command line of git, which other local users can see in the
# process list.
push_branches() {
  local dir="$1" repo="$2" auth attempt
  shift 2
  auth="$(printf '%s:%s' "$FJ_ADMIN_USER" "$(env_get FORGEJO_ADMIN_PASSWORD)" | base64 -w0)"
  chmod 600 "$dir/.git/config"
  printf '[http]\n\textraHeader = Authorization: Basic %s\n' "$auth" >> "$dir/.git/config"
  clean_git -C "$dir" push -q "$FORGEJO_URL/$FJ_ORG/$repo.git" "$@"
  # Forgejo registers the pushed branches after it answered the push, and its API refuses a new branch until then.
  for ((attempt = 0; attempt < 60; attempt++)); do
    repo_is_empty "$repo" || return 0
    sleep 1
  done
  die "Forgejo still reports $FJ_ORG/$repo as empty after the push"
}

new_work_dir() {
  local dir="$E2E_STATE_DIR/work/$1"
  rm -rf "$dir"
  mkdir -p "$dir"
  clean_git -C "$dir" init -q
  printf '%s' "$dir"
}

seed_shop_content() {
  local dir
  dir="$(new_work_dir shop)"
  log "Writing the history of $FJ_ORG/shop: main, fix/rounding and feature/discount-codes"
  mkdir -p "$dir/src" "$dir/tests"

  cat > "$dir/README.md" <<'EOF'
# Shop

The shop service of Acme. It keeps the cart of a customer and computes the totals of a checkout.

## Development

```bash
npm install
npm test
```
EOF
  cat > "$dir/package.json" <<'EOF'
{
  "name": "acme-shop",
  "version": "1.0.0",
  "private": true,
  "type": "module",
  "scripts": {
    "test": "vitest run"
  },
  "devDependencies": {
    "typescript": "^5.6.0",
    "vitest": "^3.0.0"
  }
}
EOF
  cat > "$dir/src/catalog.ts" <<'EOF'
export interface Product {
  sku: string
  name: string
  price: number
}

export const products: Product[] = [
  { sku: 'MUG-001', name: 'Coffee mug', price: 12.5 },
  { sku: 'TEE-002', name: 'T-shirt', price: 24.9 },
  { sku: 'CAP-003', name: 'Cap', price: 18 },
]

export function findProduct(sku: string): Product | undefined {
  return products.find((product) => product.sku === sku)
}
EOF
  cat > "$dir/src/pricing.ts" <<'EOF'
export const TAX_RATE = 0.19

export function roundCurrency(amount: number): number {
  return Math.floor(amount * 100) / 100
}

export function withTax(net: number): number {
  return roundCurrency(net * (1 + TAX_RATE))
}
EOF
  cat > "$dir/src/cart.ts" <<'EOF'
import { findProduct } from './catalog'
import { roundCurrency } from './pricing'

export interface CartLine {
  sku: string
  quantity: number
  unitPrice: number
}

export class Cart {
  private readonly lines: CartLine[] = []

  add(sku: string, quantity = 1): void {
    const product = findProduct(sku)
    if (!product) {
      throw new Error(`Unknown product ${sku}`)
    }
    const existing = this.lines.find((line) => line.sku === sku)
    if (existing) {
      existing.quantity += quantity
      return
    }
    this.lines.push({ sku, quantity, unitPrice: product.price })
  }

  remove(sku: string): void {
    const index = this.lines.findIndex((line) => line.sku === sku)
    if (index >= 0) {
      this.lines.splice(index, 1)
    }
  }

  items(): readonly CartLine[] {
    return this.lines
  }

  subtotal(): number {
    return roundCurrency(this.lines.reduce((sum, line) => sum + line.quantity * line.unitPrice, 0))
  }
}
EOF
  cat > "$dir/tests/cart.test.ts" <<'EOF'
import { describe, expect, it } from 'vitest'
import { Cart } from '../src/cart'

describe('Cart', () => {
  it('adds up the lines', () => {
    const cart = new Cart()
    cart.add('MUG-001', 2)
    cart.add('CAP-003')
    expect(cart.subtotal()).toBe(43)
  })
})
EOF
  cat > "$dir/tests/legacy-pricing.test.ts" <<'EOF'
import { expect, it } from 'vitest'
import { withTax } from '../src/pricing'

it('adds the tax', () => {
  expect(withTax(100)).toBe(119)
})
EOF
  commit_as "$dir" "$FJ_ADMIN_USER" "Acme Maintainer" "Set up the shop service"

  cat > "$dir/src/checkout.ts" <<'EOF'
import { Cart } from './cart'
import { withTax } from './pricing'

export function checkoutSummary(cart: Cart): string {
  const net = cart.subtotal()
  return `Items: ${cart.items().length}, net ${net.toFixed(2)}, gross ${withTax(net).toFixed(2)}`
}
EOF
  commit_as "$dir" "$FJ_ALICE_USER" "Alice Example" "Add the checkout summary"

  # fix/rounding changes only the rounding function, so it merges without touching the lines of the feature branch.
  clean_git -C "$dir" checkout -q -b fix/rounding
  cat > "$dir/src/pricing.ts" <<'EOF'
export const TAX_RATE = 0.19

export function roundCurrency(amount: number): number {
  return Math.round((amount + Number.EPSILON) * 100) / 100
}

export function withTax(net: number): number {
  return roundCurrency(net * (1 + TAX_RATE))
}
EOF
  commit_as "$dir" "$FJ_ALICE_USER" "Alice Example" "Round totals to the nearest cent"

  clean_git -C "$dir" checkout -q main
  clean_git -C "$dir" checkout -q -b feature/discount-codes
  cat > "$dir/src/discounts.ts" <<'EOF'
export interface DiscountCode {
  code: string
  percent: number
  expiresAt?: Date
}

const codes: DiscountCode[] = [
  { code: 'WELCOME10', percent: 10 },
  { code: 'SUMMER25', percent: 25, expiresAt: new Date('2026-09-30') },
]

export function discountFor(code: string): DiscountCode | undefined {
  const match = codes.find((candidate) => candidate.code === code.toUpperCase())
  if (match?.expiresAt && match.expiresAt < new Date()) {
    return undefined
  }
  return match
}
EOF
  cat > "$dir/src/cart.ts" <<'EOF'
import { findProduct } from './catalog'
import { DiscountCode, discountFor } from './discounts'
import { roundCurrency } from './pricing'

export interface CartLine {
  sku: string
  quantity: number
  unitPrice: number
}

export class Cart {
  private readonly lines: CartLine[] = []
  private discount: DiscountCode | undefined

  add(sku: string, quantity = 1): void {
    const product = findProduct(sku)
    if (!product) {
      throw new Error(`Unknown product ${sku}`)
    }
    const existing = this.lines.find((line) => line.sku === sku)
    if (existing) {
      existing.quantity += quantity
      return
    }
    this.lines.push({ sku, quantity, unitPrice: product.price })
  }

  remove(sku: string): void {
    const index = this.lines.findIndex((line) => line.sku === sku)
    if (index >= 0) {
      this.lines.splice(index, 1)
    }
  }

  items(): readonly CartLine[] {
    return this.lines
  }

  applyDiscount(code: string): void {
    this.discount = discountFor(code)
  }

  subtotal(): number {
    return roundCurrency(this.lines.reduce((sum, line) => sum + line.quantity * line.unitPrice, 0))
  }

  total(): number {
    const subtotal = this.subtotal()
    if (!this.discount) {
      return subtotal
    }
    return roundCurrency(subtotal - (subtotal * this.discount.percent) / 100)
  }
}
EOF
  cat > "$dir/src/checkout.ts" <<'EOF'
import { Cart } from './cart'
import { withTax } from './pricing'

export function checkoutSummary(cart: Cart): string {
  const net = cart.total()
  return `Items: ${cart.items().length}, net ${net.toFixed(2)}, gross ${withTax(net).toFixed(2)}`
}
EOF
  commit_as "$dir" "$FJ_ALICE_USER" "Alice Example" "Add discount codes to the cart"

  cat >> "$dir/README.md" <<'EOF'

## Discount codes

A cart accepts one discount code. `Cart.applyDiscount` looks the code up in `src/discounts.ts`; an unknown or
expired code removes the discount. `Cart.total` subtracts the percentage of the code from the subtotal.
EOF
  rm -f "$dir/tests/legacy-pricing.test.ts"
  cat > "$dir/tests/discounts.test.ts" <<'EOF'
import { describe, expect, it } from 'vitest'
import { Cart } from '../src/cart'

describe('discount codes', () => {
  it('subtracts the percentage of the code', () => {
    const cart = new Cart()
    cart.add('TEE-002', 2)
    cart.applyDiscount('welcome10')
    expect(cart.total()).toBe(44.82)
  })

  it('ignores an unknown code', () => {
    const cart = new Cart()
    cart.add('CAP-003')
    cart.applyDiscount('NOPE')
    expect(cart.total()).toBe(18)
  })
})
EOF
  commit_as "$dir" "$FJ_ALICE_USER" "Alice Example" "Document discount codes and replace the legacy pricing test"

  push_branches "$dir" shop main fix/rounding feature/discount-codes
  rm -rf "$dir"
}

seed_billing_content() {
  local dir
  dir="$(new_work_dir billing)"
  log "Writing the history of $FJ_ORG/billing: main and feature/due-dates"
  mkdir -p "$dir/billing"
  cat > "$dir/README.md" <<'EOF'
# Billing

Creates the invoices of Acme orders.
EOF
  : > "$dir/billing/__init__.py"
  cat > "$dir/billing/invoice.py" <<'EOF'
from dataclasses import dataclass
from decimal import Decimal


@dataclass
class InvoiceLine:
    description: str
    quantity: int
    unit_price: Decimal


def invoice_total(lines: list[InvoiceLine]) -> Decimal:
    return sum((line.unit_price * line.quantity for line in lines), Decimal("0"))
EOF
  commit_as "$dir" "$FJ_ADMIN_USER" "Acme Maintainer" "Set up the billing service"

  clean_git -C "$dir" checkout -q -b feature/due-dates
  cat > "$dir/billing/invoice.py" <<'EOF'
from dataclasses import dataclass
from datetime import date, timedelta
from decimal import Decimal


@dataclass
class InvoiceLine:
    description: str
    quantity: int
    unit_price: Decimal


def invoice_total(lines: list[InvoiceLine]) -> Decimal:
    return sum((line.unit_price * line.quantity for line in lines), Decimal("0"))


def due_date(issued: date, days: int = 30) -> date:
    return issued + timedelta(days=days)
EOF
  commit_as "$dir" "$FJ_ALICE_USER" "Alice Example" "Add due dates to invoices"

  push_branches "$dir" billing main feature/due-dates
  rm -rf "$dir"
}

# ensure_renamed_cart_test: feature/discount-codes renames tests/cart.test.ts to tests/cart-lines.test.ts, so the open
# pull request changes files of every kind: it modifies src/cart.ts, adds src/discounts.ts, deletes
# tests/legacy-pricing.test.ts and renames the cart test. alice commits the rename on the branch through the contents
# API, which also brings a shop repository of an earlier seed up to date. The rename leaves the lines of the line
# comments of bob unchanged.
ensure_renamed_cart_test() {
  local branch="feature/discount-codes" content sha body
  fj GET "/repos/$FJ_ORG/shop/contents/tests/cart-lines.test.ts?ref=$branch"
  [ "$HTTP_STATUS" = "200" ] && return 0
  expect_status "Reading tests/cart-lines.test.ts on $branch of $FJ_ORG/shop" 404
  fj GET "/repos/$FJ_ORG/shop/contents/tests/cart.test.ts?ref=$branch"
  expect_status "Reading tests/cart.test.ts on $branch of $FJ_ORG/shop" 200
  content="$(jq -r '.content' <<< "$HTTP_BODY" | tr -d '\n')"
  sha="$(jq -r '.sha' <<< "$HTTP_BODY")"
  log "Renaming tests/cart.test.ts to tests/cart-lines.test.ts on $branch of $FJ_ORG/shop as $FJ_ALICE_USER"
  body="$(jq -n --arg b "$branch" --arg c "$content" --arg s "$sha" \
    '{branch: $b, from_path: "tests/cart.test.ts", sha: $s, content: $c, message: "Name the cart test after the cart lines it checks"}')"
  fj_token "$(env_get FORGEJO_ALICE_TOKEN)" PUT "/repos/$FJ_ORG/shop/contents/tests/cart-lines.test.ts" "$body"
  expect_status "Renaming the cart test on $branch of $FJ_ORG/shop" 200 201
}

# --- Pull requests -----------------------------------------------------------------------------------------------

# Prints the number of the pull request whose head is the branch, or nothing. The listing is read page by page up to
# the first empty page, because Forgejo returns at most its configured page size, which can be smaller than the limit.
find_pull_request() {
  local repo="$1" head="$2" page=1 number=""
  while :; do
    fj GET "/repos/$FJ_ORG/$repo/pulls?state=all&limit=50&page=$page"
    expect_status "Listing the pull requests of $FJ_ORG/$repo" 200
    number="$(jq -r --arg h "$head" '[.[] | select(.head.ref == $h)][0].number // empty' <<< "$HTTP_BODY")"
    [ -z "$number" ] && [ "$(jq 'length' <<< "$HTTP_BODY")" -gt 0 ] || break
    [ "$page" -lt 1000 ] || die "Listing the pull requests of $FJ_ORG/$repo did not end after $page pages."
    page=$((page + 1))
  done
  printf '%s' "$number"
}

# ensure_open_pull_request <repo> <number>: reopens a pull request that was closed without a merge. A merged pull
# request cannot be reopened, and the environment then has to be created again.
ensure_open_pull_request() {
  local repo="$1" number="$2"
  fj GET "/repos/$FJ_ORG/$repo/pulls/$number"
  expect_status "Reading pull request $number of $FJ_ORG/$repo" 200
  [ "$(jq -r '.state' <<< "$HTTP_BODY")" = "open" ] && return 0
  [ "$(jq -r '.merged' <<< "$HTTP_BODY")" != "true" ] \
    || die "Pull request $number of $FJ_ORG/$repo was merged and cannot be opened again. Run 'down' and 'up' to start over."
  log "Reopening pull request $number of $FJ_ORG/$repo"
  fj_token "$(env_get FORGEJO_ALICE_TOKEN)" PATCH "/repos/$FJ_ORG/$repo/pulls/$number" '{"state":"open"}'
  expect_status "Reopening pull request $number of $FJ_ORG/$repo" 201 200
}

# ensure_pull_request <repo> <head> <title> <body>: opened by alice with her token. Prints the number.
ensure_pull_request() {
  local repo="$1" head="$2" title="$3" description="$4" number body
  number="$(find_pull_request "$repo" "$head")"
  if [ -z "$number" ]; then
    log "Opening the pull request $head -> main in $FJ_ORG/$repo as $FJ_ALICE_USER"
    body="$(jq -n --arg h "$head" --arg t "$title" --arg b "$description" '{base: "main", head: $h, title: $t, body: $b}')"
    fj_token "$(env_get FORGEJO_ALICE_TOKEN)" POST "/repos/$FJ_ORG/$repo/pulls" "$body"
    expect_status "Opening the pull request $head in $FJ_ORG/$repo" 201
    number="$(jq -r '.number' <<< "$HTTP_BODY")"
  fi
  printf '%s' "$number"
}

# ensure_bob_pull_request: bob's open pull request feature/gift-cards -> main of acme/shop, on which alice votes. bob
# writes the branch through the contents API with his token, so the commit and the pull request carry his account.
# Prints the number.
ensure_bob_pull_request() {
  local branch="feature/gift-cards" bob_token number body content
  bob_token="$(env_get FORGEJO_BOB_TOKEN)"
  fj GET "/repos/$FJ_ORG/shop/branches/$branch"
  if [ "$HTTP_STATUS" = "404" ]; then
    log "Committing docs/gift-cards.md on the new branch $branch of $FJ_ORG/shop as $FJ_BOB_USER"
    content="$(printf '# Gift cards\n\nCustomers can pay part of an order with a gift card.\n' | base64 -w0)"
    body="$(jq -n --arg b "$branch" --arg c "$content" '{branch: "main", new_branch: $b, content: $c, message: "Describe gift cards"}')"
    fj_token "$bob_token" POST "/repos/$FJ_ORG/shop/contents/docs/gift-cards.md" "$body"
    expect_status "Committing docs/gift-cards.md on $branch of $FJ_ORG/shop" 201
  else
    expect_status "Reading the branch $branch of $FJ_ORG/shop" 200
  fi
  number="$(find_pull_request shop "$branch")"
  if [ -z "$number" ]; then
    log "Opening the pull request $branch -> main in $FJ_ORG/shop as $FJ_BOB_USER"
    body="$(jq -n --arg h "$branch" \
      '{base: "main", head: $h, title: "Add gift cards", body: "Describes how customers pay part of an order with a gift card."}')"
    fj_token "$bob_token" POST "/repos/$FJ_ORG/shop/pulls" "$body"
    expect_status "Opening the pull request $branch in $FJ_ORG/shop" 201
    number="$(jq -r '.number' <<< "$HTTP_BODY")"
  fi
  printf '%s' "$number"
}

# ensure_release_branch: the branch release of acme/shop with a protection that requires one approval, so the live check
# of merges finds a pull request that Forgejo refuses to merge until a reviewer approves it.
ensure_release_branch() {
  fj GET "/repos/$FJ_ORG/shop/branches/release"
  if [ "$HTTP_STATUS" = "404" ]; then
    log "Creating the branch release of $FJ_ORG/shop from main"
    fj POST "/repos/$FJ_ORG/shop/branches" '{"new_branch_name":"release","old_branch_name":"main"}'
    expect_status "Creating the branch release of $FJ_ORG/shop" 201
  else
    expect_status "Reading the branch release of $FJ_ORG/shop" 200
  fi
  fj GET "/repos/$FJ_ORG/shop/branch_protections/release"
  [ "$HTTP_STATUS" = "200" ] && return 0
  log "Protecting the branch release of $FJ_ORG/shop with one required approval"
  fj POST "/repos/$FJ_ORG/shop/branch_protections" '{"rule_name":"release","branch_name":"release","required_approvals":1}'
  expect_status "Protecting the branch release of $FJ_ORG/shop" 201
}

# ensure_merge_styles: acme/shop allows every merge style of Forgejo except fast-forward-only, so the live check of merges
# has a style that the repository refuses.
ensure_merge_styles() {
  fj GET "/repos/$FJ_ORG/shop"
  expect_status "Reading the repository $FJ_ORG/shop" 200
  [ "$(jq -r '.allow_fast_forward_only_merge' <<< "$HTTP_BODY")" = "false" ] && return 0
  log "Turning off the merge style fast-forward-only in $FJ_ORG/shop"
  fj PATCH "/repos/$FJ_ORG/shop" '{"allow_fast_forward_only_merge":false}'
  expect_status "Turning off fast-forward-only in $FJ_ORG/shop" 200
}

merge_pull_request() {
  local repo="$1" number="$2" attempt
  fj GET "/repos/$FJ_ORG/$repo/pulls/$number"
  expect_status "Reading pull request $number of $FJ_ORG/$repo" 200
  [ "$(jq -r '.merged' <<< "$HTTP_BODY")" = "true" ] && return 0
  log "Merging pull request $number of $FJ_ORG/$repo as $FJ_ADMIN_USER"
  # Forgejo checks the mergeability of a new pull request in a queue and refuses the merge until the check ends.
  for ((attempt = 0; attempt < 60; attempt++)); do
    fj POST "/repos/$FJ_ORG/$repo/pulls/$number/merge" \
      '{"Do":"merge","merge_message_field":"Merge the rounding fix","delete_branch_after_merge":false}'
    [ "$HTTP_STATUS" = "200" ] && return 0
    sleep 1
  done
  die "Forgejo did not merge pull request $number of $FJ_ORG/$repo: HTTP $HTTP_STATUS ${HTTP_BODY:0:300}"
}

close_pull_request() {
  local repo="$1" number="$2"
  fj GET "/repos/$FJ_ORG/$repo/pulls/$number"
  expect_status "Reading pull request $number of $FJ_ORG/$repo" 200
  [ "$(jq -r '.state' <<< "$HTTP_BODY")" = "closed" ] && return 0
  log "Closing pull request $number of $FJ_ORG/$repo without merging"
  fj_token "$(env_get FORGEJO_ALICE_TOKEN)" PATCH "/repos/$FJ_ORG/$repo/pulls/$number" '{"state":"closed"}'
  expect_status "Closing pull request $number of $FJ_ORG/$repo" 201 200
}

seed_discussion() {
  local repo="$1" number="$2" bob_token alice_token comments comment_id body
  bob_token="$(env_get FORGEJO_BOB_TOKEN)"
  alice_token="$(env_get FORGEJO_ALICE_TOKEN)"

  # The general comment of bob and the answer of alice are checked one by one, so a run that stopped between the two
  # requests adds the missing answer on the next run.
  fj GET "/repos/$FJ_ORG/$repo/issues/$number/comments"
  expect_status "Listing the comments of pull request $number" 200
  comments="$HTTP_BODY"
  comment_id="$(jq -r --arg u "$FJ_BOB_USER" '[.[] | select(.user.login == $u)][0].id // empty' <<< "$comments")"
  if [ -z "$comment_id" ]; then
    log "Adding the general comment of $FJ_BOB_USER to pull request $number"
    fj_token "$bob_token" POST "/repos/$FJ_ORG/$repo/issues/$number/comments" \
      '{"body":"Do the discount codes also apply to items that are already reduced? The ticket does not say."}'
    expect_status "General comment of $FJ_BOB_USER" 201
    comment_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  fi
  env_set FORGEJO_SHOP_GENERAL_COMMENT_ID "$comment_id"
  if [ -z "$(jq -r --arg u "$FJ_ALICE_USER" '.[] | select(.user.login == $u) | .id' <<< "$comments")" ]; then
    log "Adding the answer of $FJ_ALICE_USER to pull request $number"
    fj_token "$alice_token" POST "/repos/$FJ_ORG/$repo/issues/$number/comments" \
      '{"body":"> Do the discount codes also apply to items that are already reduced?\n\nYes, for now they apply to the whole subtotal. I will ask product before we release it."}'
    expect_status "Answer of $FJ_ALICE_USER" 201
  fi

  fj GET "/repos/$FJ_ORG/$repo/pulls/$number/reviews"
  expect_status "Listing the reviews of pull request $number" 200
  if [ -z "$(jq -r --arg u "$FJ_BOB_USER" '.[] | select(.user.login == $u) | .id' <<< "$HTTP_BODY")" ]; then
    log "Adding the line comments of $FJ_BOB_USER to pull request $number"
    body="$(jq -n '{
      event: "COMMENT",
      body: "Two notes on the discount handling.",
      comments: [
        {path: "src/discounts.ts", new_position: 13,
         body: "A code entered with surrounding spaces does not match. Should `discountFor` trim the input?"},
        {path: "src/cart.ts", new_position: 40,
         body: "An unknown code silently removes a discount that was applied before. Is that intended?"}
      ]}')"
    fj_token "$bob_token" POST "/repos/$FJ_ORG/$repo/pulls/$number/reviews" "$body"
    expect_status "Review of $FJ_BOB_USER" 200
    env_set FORGEJO_SHOP_REVIEW_ID "$(jq -r '.id' <<< "$HTTP_BODY")"
  fi
}

# ensure_linked_issue <repo> <pull request number>: an issue of alice that the description of the pull request references
# as #n, so the PR view lists it with the linked items. Issues and pull requests share their numbers in a repository, so
# the issue is opened after the pull requests, whose numbers stay the same. The reference is appended to the
# description once, with a word that does not close the issue when the pull request is merged.
ensure_linked_issue() {
  local repo="$1" number="$2" title="Support discount codes at checkout" alice_token issue description body
  alice_token="$(env_get FORGEJO_ALICE_TOKEN)"
  fj GET "/repos/$FJ_ORG/$repo/issues?type=issues&state=all&limit=50"
  expect_status "Listing the issues of $FJ_ORG/$repo" 200
  issue="$(jq -r --arg t "$title" '[.[] | select(.title == $t)][0].number // empty' <<< "$HTTP_BODY")"
  if [ -z "$issue" ]; then
    log "Opening the issue for the discount codes in $FJ_ORG/$repo as $FJ_ALICE_USER"
    body="$(jq -n --arg t "$title" \
      '{title: $t, body: "Customers ask for a field at checkout where they can enter the discount code from the newsletter."}')"
    fj_token "$alice_token" POST "/repos/$FJ_ORG/$repo/issues" "$body"
    expect_status "Opening the issue in $FJ_ORG/$repo" 201
    issue="$(jq -r '.number' <<< "$HTTP_BODY")"
  fi

  fj GET "/repos/$FJ_ORG/$repo/pulls/$number"
  expect_status "Reading pull request $number of $FJ_ORG/$repo" 200
  description="$(jq -r '.body // ""' <<< "$HTTP_BODY")"
  if ! [[ "$description" =~ (^|[^[:alnum:]_])#${issue}([^0-9]|$) ]]; then
    log "Referencing issue $issue in the description of pull request $number"
    body="$(jq -n --arg b "$description

Requested in #$issue." '{body: $b}')"
    fj_token "$alice_token" PATCH "/repos/$FJ_ORG/$repo/pulls/$number" "$body"
    expect_status "Referencing issue $issue in pull request $number" 201 200
  fi
  env_set FORGEJO_SHOP_ISSUE "$issue"
}

seed_forgejo() {
  local merged open bob_open closed
  wait_for_http "Forgejo" "$FORGEJO_URL/api/v1/version" 60
  env_set FORGEJO_URL "$FORGEJO_URL"

  ensure_forgejo_admin
  ensure_forgejo_user "$FJ_SERVICE_USER" "Meister ProPR (E2E)" FORGEJO_SERVICE
  ensure_forgejo_user "$FJ_ALICE_USER" "Alice Example" FORGEJO_ALICE
  ensure_forgejo_user "$FJ_BOB_USER" "Bob Example" FORGEJO_BOB
  ensure_forgejo_token "$FJ_SERVICE_USER" FORGEJO_SERVICE "$FJ_SERVICE_SCOPES"
  ensure_forgejo_token "$FJ_ALICE_USER" FORGEJO_ALICE "$FJ_PERSON_SCOPES"
  ensure_forgejo_token "$FJ_BOB_USER" FORGEJO_BOB "$FJ_PERSON_SCOPES"

  ensure_org
  ensure_team developers "People who build the Acme services" "$FJ_ALICE_USER" "$FJ_BOB_USER"
  ensure_team propr "The review service account of ProPR" "$FJ_SERVICE_USER"
  ensure_repo shop "The shop service"
  ensure_repo billing "The billing service"
  env_set FORGEJO_ORG "$FJ_ORG"

  if repo_is_empty shop; then
    seed_shop_content
  fi
  ensure_renamed_cart_test
  ensure_release_branch
  ensure_merge_styles
  if repo_is_empty billing; then
    seed_billing_content
  fi

  merged="$(ensure_pull_request shop fix/rounding "Round totals to the nearest cent" \
    "roundCurrency cut off fractions of a cent, so 0.105 became 0.10. It now rounds to the nearest cent.")"
  merge_pull_request shop "$merged"
  open="$(ensure_pull_request shop feature/discount-codes "Add discount codes" \
    "Customers can enter one discount code per cart.

- \`src/discounts.ts\` holds the codes and their expiry.
- \`Cart.total\` subtracts the percentage of the code.
- The legacy pricing test is replaced by tests of the discount codes.
- The cart test is named after the cart lines it checks.")"
  ensure_open_pull_request shop "$open"
  seed_discussion shop "$open"
  ensure_linked_issue shop "$open"
  bob_open="$(ensure_bob_pull_request)"
  ensure_open_pull_request shop "$bob_open"
  closed="$(ensure_pull_request billing feature/due-dates "Add due dates to invoices" \
    "Adds a due date helper. Superseded by the payment terms work, so this stays closed.")"
  close_pull_request billing "$closed"

  env_set FORGEJO_SHOP_MERGED_PR "$merged"
  env_set FORGEJO_SHOP_OPEN_PR "$open"
  env_set FORGEJO_SHOP_BOB_PR "$bob_open"
  env_set FORGEJO_BILLING_CLOSED_PR "$closed"
  log "Forgejo seeded: acme/shop pull requests $open and $bob_open (bob) open, $merged merged, issue $(env_get FORGEJO_SHOP_ISSUE), protected branch release; acme/billing pull request $closed closed"
}
