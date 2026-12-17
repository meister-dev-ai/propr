#!/usr/bin/env bash
# Seeding of ProPR through its HTTP API: administrator token, client, Forgejo connection, scope, reviewer identity,
# the repository acme/shop, the local user alice with her Forgejo token as personal source control token, the AI
# connection to the mock AI service with its model as the single chat model of the client, and a second client that
# reaches acme/shop through an organization scope. Every step reuses what exists. Sourced by hub-env.sh.

PP_CLIENT_NAME="Acme"
PP_SECOND_CLIENT_NAME="Acme Platform"
PP_ALICE_USER="alice"
PP_TOKEN_LABEL="hub-e2e"
PP_AI_CONNECTION_NAME="Mock AI (e2e)"
PP_AI_PROVIDER="meisterdev/openAiCompatible"
PP_AI_CHAT_MODEL="local-review-chat"

# ProPR API request with the access token of the administrator session.
pp() {
  local method="$1" path="$2" body="${3:-}" args
  args=(-H "Authorization: Bearer $PP_ACCESS_TOKEN" -H 'Accept: application/json')
  [ -z "$body" ] || args+=(-H 'Content-Type: application/json' --data "$body")
  http_request "$method" "$API_URL$path" "${args[@]}"
}

# propr_login <user> <password>: prints the access token.
propr_login() {
  local body
  body="$(jq -n --arg u "$1" --arg p "$2" '{username: $u, password: $p}')"
  http_request POST "$API_URL/auth/login" -H 'Content-Type: application/json' --data "$body"
  expect_status "ProPR sign-in of $1" 200
  jq -r '.accessToken' <<< "$HTTP_BODY"
}

# ensure_propr_pat <env key> <access token>: keeps a stored ProPR personal access token that still authenticates,
# otherwise issues a new one for the signed-in account.
ensure_propr_pat() {
  local key="$1" access_token="$2" pat
  pat="$(env_get "$key")"
  if [ -n "$pat" ]; then
    http_request GET "$API_URL/auth/me" -H "X-User-Pat: $pat"
    [ "$HTTP_STATUS" = "200" ] && return 0
  fi
  http_request POST "$API_URL/users/me/pats" -H "Authorization: Bearer $access_token" \
    -H 'Content-Type: application/json' --data "{\"label\":\"$PP_TOKEN_LABEL\"}"
  expect_status "Issuing a ProPR personal access token ($key)" 200 201
  env_set "$key" "$(jq -r '.token' <<< "$HTTP_BODY")"
}

activate_license_if_given() {
  local file="${E2E_PROPR_LICENSE_FILE:-}" body
  [ -n "$file" ] || return 0
  [ -f "$file" ] || die "E2E_PROPR_LICENSE_FILE points to '$file', which does not exist."
  log "Activating the license from $file"
  body="$(jq -n --rawfile t "$file" '{token: ($t | gsub("^\\s+|\\s+$"; ""))}')"
  pp PUT /admin/licensing/license "$body"
  expect_status "Activating the license" 200 201 204
}

ensure_client() {
  local tenant_id client_id body
  pp GET /admin/tenants
  expect_status "Listing the tenants" 200
  # Without the multi-tenancy capability the installation has the built-in System tenant only.
  tenant_id="$(jq -r '(.items? // .) | ([.[] | select((.slug // "") == "system")][0].id // .[0].id)' <<< "$HTTP_BODY")"
  [ -n "$tenant_id" ] && [ "$tenant_id" != "null" ] || die "ProPR listed no tenant: ${HTTP_BODY:0:300}"
  env_set PROPR_TENANT_ID "$tenant_id"

  pp GET /clients
  expect_status "Listing the clients" 200
  client_id="$(jq -r --arg n "$PP_CLIENT_NAME" '[.[] | select(.displayName == $n)][0].id // empty' <<< "$HTTP_BODY")"
  if [ -z "$client_id" ]; then
    log "Creating the ProPR client $PP_CLIENT_NAME"
    body="$(jq -n --arg n "$PP_CLIENT_NAME" --arg t "$tenant_id" '{displayName: $n, tenantId: $t}')"
    pp POST /clients "$body"
    expect_status "Creating the client" 201
    client_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  fi
  env_set PROPR_CLIENT_NAME "$PP_CLIENT_NAME"
  env_set PROPR_CLIENT_ID "$client_id"
}

# Sets storeThreads and storeDiffs of an existing connection to E2E_STORE_THREADS and E2E_STORE_DIFFS where these
# variables are set. An unset variable keeps the value of the connection, which may have been changed in the console.
reconcile_connection_retention() {
  local client_id="$1" connection_id="$2" connection="$3" body
  body="$(jq -cn --argjson current "$connection" --arg threads "${E2E_STORE_THREADS:-}" --arg diffs "${E2E_STORE_DIFFS:-}" '
    def flag: if . == "true" then true elif . == "false" then false else error("not a boolean") end;
    {}
    | if $threads != "" and ($threads | flag) != ($current.storeThreads // false)
        then .storeThreads = ($threads | flag) else . end
    | if $diffs != "" and ($diffs | flag) != ($current.storeDiffs // false)
        then .storeDiffs = ($diffs | flag) else . end' 2>/dev/null)" \
    || die "E2E_STORE_THREADS and E2E_STORE_DIFFS must be true or false."
  [ "$body" != "{}" ] || return 0
  log "Changing the retention settings of the Forgejo connection: $body"
  pp PATCH "/clients/$client_id/provider-connections/$connection_id" "$body"
  expect_status "Changing the retention settings of the connection" 200
}

ensure_connection() {
  local client_id token connection connection_id body
  client_id="$(env_get PROPR_CLIENT_ID)"
  token="$(env_get FORGEJO_SERVICE_TOKEN)"
  pp PATCH /admin/providers/forgejo '{"isEnabled":true}'
  expect_status "Enabling the Forgejo provider family" 200

  pp GET "/clients/$client_id/provider-connections"
  expect_status "Listing the provider connections" 200
  connection="$(jq -c --arg h "$FORGEJO_URL" \
    '[(.items? // .)[] | select(.providerFamily == "forgejo" and ((.hostBaseUrl // "") | rtrimstr("/")) == $h)][0] // empty' \
    <<< "$HTTP_BODY")"
  connection_id="$(jq -r '.id // empty' <<< "${connection:-null}")"
  if [ -z "$connection_id" ]; then
    log "Creating the Forgejo connection of the client to $FORGEJO_URL"
    body="$(jq -n --arg h "$FORGEJO_URL" --arg s "$token" \
      --argjson threads "${E2E_STORE_THREADS:-false}" --argjson diffs "${E2E_STORE_DIFFS:-false}" \
      '{providerFamily: "forgejo", hostBaseUrl: $h, authenticationKind: "personalAccessToken",
        displayName: "Forgejo (e2e)", secret: $s, isActive: true, storeThreads: $threads, storeDiffs: $diffs}')"
    pp POST "/clients/$client_id/provider-connections" "$body"
    expect_status "Creating the Forgejo connection" 201
    connection_id="$(jq -r '.id' <<< "$HTTP_BODY")"
    env_set PROPR_CONNECTION_TOKEN "$token"
  else
    if [ "$(env_get PROPR_CONNECTION_TOKEN)" != "$token" ]; then
      log "Replacing the secret of the Forgejo connection with the current token of $FJ_SERVICE_USER"
      pp PATCH "/clients/$client_id/provider-connections/$connection_id" "$(jq -n --arg s "$token" '{secret: $s}')"
      expect_status "Replacing the connection secret" 200
      env_set PROPR_CONNECTION_TOKEN "$token"
    fi
    reconcile_connection_retention "$client_id" "$connection_id" "$connection"
  fi
  env_set PROPR_CONNECTION_ID "$connection_id"

  pp POST "/clients/$client_id/provider-connections/$connection_id/verify"
  expect_status "Verifying the Forgejo connection" 200
  [ "$(jq -r '.verificationStatus' <<< "$HTTP_BODY")" = "verified" ] \
    || die "The Forgejo connection did not verify: $(jq -c '{verificationStatus, lastVerificationError}' <<< "$HTTP_BODY")"
  log "The Forgejo connection $connection_id verifies"
}

ensure_scope() {
  local client_id connection_id scope_id body
  client_id="$(env_get PROPR_CLIENT_ID)"
  connection_id="$(env_get PROPR_CONNECTION_ID)"
  pp GET "/clients/$client_id/provider-connections/$connection_id/scopes"
  expect_status "Listing the scopes" 200
  scope_id="$(jq -r --arg o "$FJ_ORG" '[(.items? // .)[] | select(.externalScopeId == $o)][0].id // empty' <<< "$HTTP_BODY")"
  if [ -z "$scope_id" ]; then
    log "Adding the scope $FJ_ORG to the Forgejo connection"
    body="$(jq -n --arg o "$FJ_ORG" --arg p "$FORGEJO_URL/$FJ_ORG" \
      '{scopeType: "organization", externalScopeId: $o, scopePath: $p, displayName: "Acme Corp", isEnabled: true}')"
    pp POST "/clients/$client_id/provider-connections/$connection_id/scopes" "$body"
    expect_status "Adding the scope $FJ_ORG" 201 200
    scope_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  fi
  env_set PROPR_SCOPE_ID "$scope_id"
}

ensure_reviewer_identity() {
  local client_id connection_id candidate
  client_id="$(env_get PROPR_CLIENT_ID)"
  connection_id="$(env_get PROPR_CONNECTION_ID)"
  pp GET "/clients/$client_id/provider-connections/$connection_id/reviewer-identity"
  [ "$HTTP_STATUS" = "200" ] && return 0
  pp GET "/clients/$client_id/provider-connections/$connection_id/reviewer-identities/resolve?search=$FJ_SERVICE_USER"
  expect_status "Resolving the reviewer identity $FJ_SERVICE_USER" 200
  candidate="$(jq -c --arg l "$FJ_SERVICE_USER" \
    '[.[] | select(.login == $l)][0] | {externalUserId, login, displayName, isBot}' <<< "$HTTP_BODY")"
  [ "$candidate" != "null" ] && [ -n "$candidate" ] || die "Forgejo returned no account $FJ_SERVICE_USER to review as."
  log "Setting $FJ_SERVICE_USER as the reviewer identity of the connection"
  pp PUT "/clients/$client_id/provider-connections/$connection_id/reviewer-identity" "$candidate"
  expect_status "Setting the reviewer identity" 200
}

# Lists the repositories of acme through the discovery API of the connection and records their Forgejo IDs.
check_discovery() {
  local client_id connection_id names
  client_id="$(env_get PROPR_CLIENT_ID)"
  connection_id="$(env_get PROPR_CONNECTION_ID)"
  pp GET "/admin/clients/$client_id/connections/$connection_id/discovery/sources?purpose=webhook&scopeKey=$FJ_ORG&sourceKind=repository"
  expect_status "Discovering the repositories of $FJ_ORG" 200
  names="$(jq -r '[.[].displayName] | sort | join(",")' <<< "$HTTP_BODY")"
  case ",$names," in
    *",$FJ_ORG/billing,"*) ;;
    *) die "Discovery listed '$names', expected $FJ_ORG/billing and $FJ_ORG/shop." ;;
  esac
  case ",$names," in
    *",$FJ_ORG/shop,"*) ;;
    *) die "Discovery listed '$names', expected $FJ_ORG/billing and $FJ_ORG/shop." ;;
  esac
  env_set FORGEJO_SHOP_REPOSITORY_ID \
    "$(jq -r --arg n "$FJ_ORG/shop" '[.[] | select(.displayName == $n)][0].canonicalSourceRef.value' <<< "$HTTP_BODY")"
  env_set FORGEJO_BILLING_REPOSITORY_ID \
    "$(jq -r --arg n "$FJ_ORG/billing" '[.[] | select(.displayName == $n)][0].canonicalSourceRef.value' <<< "$HTTP_BODY")"
  PP_SHOP_PROJECT_KEY="$(jq -r --arg n "$FJ_ORG/shop" '[.[] | select(.displayName == $n)][0].providerProjectKey' <<< "$HTTP_BODY")"
  log "Discovery lists $names"
}

# Selects every repository of the scope for the pull request list. The index lists only selected repositories, so a
# connection without a selection shows no pull request. A selection that a test changed is replaced.
select_list_repositories() {
  local client_id="$1" connection_id="$2" scope_id="$3" path
  path="/clients/$client_id/provider-connections/$connection_id/pull-request-list/scopes/$scope_id/repositories"
  pp GET "$path"
  expect_status "Listing the repositories of $FJ_ORG for the pull request list" 200
  pp PUT "$path" "$(jq -c '{repositoryIds: [.[].repositoryId]}' <<< "$HTTP_BODY")"
  expect_status "Selecting the repositories of $FJ_ORG for the pull request list" 200
  log "The pull request list of the client $client_id shows $(jq -r '[.[].displayPath] | sort | join(", ")' <<< "$HTTP_BODY")"
}

# A review target needs the licensed capability crawl-configs. Without it the installation answers 409, and the
# environment configures a webhook for acme/shop instead, which Community edition offers.
ensure_review_target_or_webhook() {
  local client_id connection_id repository body target
  client_id="$(env_get PROPR_CLIENT_ID)"
  connection_id="$(env_get PROPR_CONNECTION_ID)"
  # Forgejo discovers the repositories of an owner by its name, and a Forgejo review target uses the connection host as
  # its scope.
  pp GET "/clients/$client_id/review-targets/repositories?connectionId=$connection_id&scopePath=$FJ_ORG"
  if [ "$HTTP_STATUS" = "200" ]; then
    repository="$(jq -c --arg n "$FJ_ORG/shop" '[.[] | select(.repositoryName == $n or .repositoryName == "shop")][0]' \
      <<< "$HTTP_BODY")"
    [ "$repository" != "null" ] || die "The review target listing has no $FJ_ORG/shop: ${HTTP_BODY:0:300}"
    body="$(jq -n --arg c "$connection_id" --arg s "$FORGEJO_URL" --argjson r "$repository" \
      '{connectionId: $c, providerProjectKey: $r.providerProjectKey, repositoryId: $r.repositoryId,
        repositoryName: $r.repositoryName, providerScopePath: $s, lifecycle: "enabled"}')"
    pp POST "/clients/$client_id/review-targets" "$body"
    expect_status "Creating the review target $FJ_ORG/shop" 200 201
    target="$HTTP_BODY"
    # ProPR answers a request for an existing target with the stored target, also when that target is disabled.
    if [ "$(jq -r '.lifecycle' <<< "$target")" = "disabled" ]; then
      log "Enabling the disabled review target $FJ_ORG/shop"
      body="$(jq -n --arg r "$(jq -r '.revision' <<< "$target")" '{expectedRevision: $r, lifecycle: "enabled"}')"
      pp PATCH "/clients/$client_id/review-targets/$(jq -r '.id' <<< "$target")/lifecycle" "$body"
      expect_status "Enabling the review target $FJ_ORG/shop" 200
      target="$HTTP_BODY"
    fi
    [ "$(jq -r '.lifecycle' <<< "$target")" = "enabled" ] \
      || die "The review target $FJ_ORG/shop is $(jq -r '.lifecycle' <<< "$target"), not enabled."
    env_set PROPR_REVIEW_TARGET_ID "$(jq -r '.id' <<< "$target")"
    env_set PROPR_SHOP_SETUP "review-target"
    log "The review target $FJ_ORG/shop exists"
    return 0
  fi
  [ "$HTTP_STATUS" = "409" ] || expect_status "Listing the repositories for review targets" 200 409
  log "Review targets need the licensed capability crawl-configs; configuring a webhook for $FJ_ORG/shop instead"
  env_set PROPR_REVIEW_TARGET_ID ""
  env_set PROPR_SHOP_SETUP "webhook"
  ensure_webhook
  ensure_forgejo_webhook
}

ensure_webhook() {
  local client_id connection_id config_id body repository_id
  client_id="$(env_get PROPR_CLIENT_ID)"
  connection_id="$(env_get PROPR_CONNECTION_ID)"
  repository_id="$(env_get FORGEJO_SHOP_REPOSITORY_ID)"
  config_id="$(env_get PROPR_WEBHOOK_CONFIG_ID)"
  if [ -n "$config_id" ]; then
    pp GET /admin/webhook-configurations
    expect_status "Listing the webhook configurations" 200
    if [ -n "$(jq -r --arg i "$config_id" '(.items? // .)[] | select(.id == $i) | .id' <<< "$HTTP_BODY")" ]; then
      return 0
    fi
  fi
  log "Creating the webhook configuration of $FJ_ORG/shop"
  # The fields follow the webhook form of the frontend: the project key from discovery, the repository by its
  # canonical reference.
  body="$(jq -n --arg c "$client_id" --arg k "$connection_id" --arg o "$FJ_ORG" --arg r "$repository_id" \
    --arg p "${PP_SHOP_PROJECT_KEY:-$FJ_ORG}" \
    '{clientId: $c, connectionId: $k, scopeKey: $o, provider: "forgejo", providerProjectKey: $p,
      enabledEvents: ["pullRequestCreated", "pullRequestUpdated", "pullRequestCommented"],
      repoFilters: [{repositoryName: ($o + "/shop"), displayName: ($o + "/shop"), targetBranchPatterns: [],
                     canonicalSourceRef: {provider: "forgejo", value: $r}}]}')"
  pp POST /admin/webhook-configurations "$body"
  expect_status "Creating the webhook configuration" 201
  env_set PROPR_WEBHOOK_CONFIG_ID "$(jq -r '.id' <<< "$HTTP_BODY")"
  env_set PROPR_WEBHOOK_SECRET "$(jq -r '.generatedSecret // empty' <<< "$HTTP_BODY")"
  env_set PROPR_WEBHOOK_URL "$(jq -r '.listenerUrl // empty' <<< "$HTTP_BODY")"
}

# Registers the listener of the webhook configuration at acme/shop, so pull request events reach the API. Forgejo runs
# in a container and reaches the host as host.containers.internal.
ensure_forgejo_webhook() {
  local listener container_url stale_hook body
  listener="$(env_get PROPR_WEBHOOK_URL)"
  [ -n "$listener" ] || return 0
  container_url="${listener/#http:\/\/localhost:/http://host.containers.internal:}"
  env_set PROPR_WEBHOOK_URL_FROM_FORGEJO "$container_url"

  fj GET "/repos/$FJ_ORG/shop/hooks"
  expect_status "Listing the webhooks of $FJ_ORG/shop" 200
  if [ -n "$(jq -r --arg u "$container_url" '.[] | select(.config.url == $u) | .id' <<< "$HTTP_BODY")" ]; then
    return 0
  fi
  # The hook that an earlier seed registered points to the listener of a webhook configuration that no longer exists.
  # The seed removes only that hook, so hooks registered for other webhook configurations keep their deliveries.
  stale_hook="$(env_get FORGEJO_SHOP_HOOK_ID)"
  if [ -n "$stale_hook" ] \
    && [ -n "$(jq -r --arg i "$stale_hook" '.[] | select((.id | tostring) == $i) | .id' <<< "$HTTP_BODY")" ]; then
    log "Removing the hook $stale_hook of an earlier seed from $FJ_ORG/shop"
    fj DELETE "/repos/$FJ_ORG/shop/hooks/$stale_hook"
    expect_status "Removing the hook $stale_hook of $FJ_ORG/shop" 204 404
  fi
  log "Registering the ProPR listener as a webhook of $FJ_ORG/shop"
  body="$(jq -n --arg u "$container_url" --arg s "$(env_get PROPR_WEBHOOK_SECRET)" \
    '{type: "forgejo", active: true, branch_filter: "*",
      config: {url: $u, content_type: "json", secret: $s},
      events: ["pull_request", "pull_request_sync", "pull_request_comment", "pull_request_review_comment",
               "issue_comment"]}')"
  fj POST "/repos/$FJ_ORG/shop/hooks" "$body"
  expect_status "Registering the webhook of $FJ_ORG/shop" 201
  env_set FORGEJO_SHOP_HOOK_ID "$(jq -r '.id' <<< "$HTTP_BODY")"
}

ensure_alice() {
  local client_id password user_id access_token body
  client_id="$(env_get PROPR_CLIENT_ID)"
  password="$(env_secret PROPR_ALICE_PASSWORD)"
  env_set PROPR_ALICE_USER "$PP_ALICE_USER"

  pp GET /admin/users
  expect_status "Listing the ProPR users" 200
  user_id="$(jq -r --arg u "$PP_ALICE_USER" '[(.items? // .)[] | select(.username == $u)][0].id // empty' <<< "$HTTP_BODY")"
  if [ -z "$user_id" ]; then
    log "Creating the local ProPR user $PP_ALICE_USER"
    body="$(jq -n --arg u "$PP_ALICE_USER" --arg p "$password" '{username: $u, password: $p, globalRole: "user"}')"
    pp POST /admin/users "$body"
    expect_status "Creating the user $PP_ALICE_USER" 201
    user_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  fi
  env_set PROPR_ALICE_ID "$user_id"

  pp GET "/admin/users/$user_id"
  expect_status "Reading the user $PP_ALICE_USER" 200
  if [ -z "$(jq -r --arg c "$client_id" '(.assignments // [])[] | select(.clientId == $c) | .clientId' <<< "$HTTP_BODY")" ]; then
    log "Giving $PP_ALICE_USER the role ClientUser on the client $PP_CLIENT_NAME"
    pp POST "/admin/users/$user_id/clients" "$(jq -n --arg c "$client_id" '{clientId: $c, role: "clientUser"}')"
    expect_status "Assigning the client role" 204 200
  fi

  access_token="$(propr_login "$PP_ALICE_USER" "$password")"
  ensure_propr_pat PROPR_ALICE_PAT "$access_token"
}

# pp_alice <method> <path> [body]: ProPR API request with the personal access token of alice.
pp_alice() {
  local method="$1" path="$2" body="${3:-}" args
  args=(-H "X-User-Pat: $(env_get PROPR_ALICE_PAT)" -H 'Accept: application/json')
  [ -z "$body" ] || args+=(-H 'Content-Type: application/json' --data "$body")
  http_request "$method" "$API_URL$path" "${args[@]}"
}

# Stores the Forgejo token of alice as her personal source control token for the organization acme, so that the PR view
# posts her comments under her Forgejo account. The host is the target of FORGEJO_URL among the hosts that ProPR offers
# alice, and the organization is FJ_ORG among the scopes of that host. A stored token of the same provider, host,
# organization and label receives the current token, because the Forgejo seed replaces a token that lacks a scope. ProPR
# checks the token with Forgejo before it stores it. The token reaches jq through the environment, so it does not
# appear in the argument list of a process.
ensure_alice_personal_token() {
  local token host scope id body
  token="$(env_get FORGEJO_ALICE_TOKEN)"
  [ -n "$token" ] || die "The env file holds no Forgejo token of alice."

  pp_alice GET /users/me/scm-credentials/options
  expect_status "Reading the hosts and organizations for personal tokens of $PP_ALICE_USER" 200
  host="$(jq -r --arg u "$FORGEJO_URL" '[.targets[]
    | select(.provider == "forgejo" and (.hostBaseUrl | rtrimstr("/") | ascii_downcase) == ($u | rtrimstr("/") | ascii_downcase))
    ][0].hostBaseUrl // empty' <<< "$HTTP_BODY")"
  scope="$(jq -r --arg h "$host" --arg o "$FJ_ORG" '[.targets[] | select(.provider == "forgejo" and .hostBaseUrl == $h) | .scopes[]
    | select(.scopePath | rtrimstr("/") | split("/") | last | ascii_downcase == ($o | ascii_downcase))][0].scopePath // empty' <<< "$HTTP_BODY")"
  [ -n "$host" ] && [ -n "$scope" ] || die "ProPR offers $PP_ALICE_USER no Forgejo organization $FJ_ORG on $FORGEJO_URL for a personal token."

  pp_alice GET /users/me/scm-credentials
  expect_status "Listing the personal tokens of $PP_ALICE_USER" 200
  id="$(jq -r --arg h "$host" --arg s "$scope" --arg l "$PP_TOKEN_LABEL" '[.[]
    | select(.provider == "forgejo" and .displayName == $l
        and (.hostBaseUrl | rtrimstr("/") | ascii_downcase) == ($h | rtrimstr("/") | ascii_downcase)
        and (.scopePath | rtrimstr("/") | ascii_downcase) == ($s | rtrimstr("/") | ascii_downcase))
    ][0].id // empty' <<< "$HTTP_BODY")"
  if [ -n "$id" ]; then
    body="$(PP_ALICE_SCM_TOKEN="$token" jq -n --arg l "$PP_TOKEN_LABEL" \
      '{displayName: $l, repositorySelection: "all", repositoryIds: [], token: env.PP_ALICE_SCM_TOKEN}')"
    pp_alice PUT "/users/me/scm-credentials/$id" "$body"
    expect_status "Replacing the personal token of $PP_ALICE_USER" 200
  else
    log "Storing the Forgejo token of $PP_ALICE_USER as her personal token for $FJ_ORG"
    body="$(PP_ALICE_SCM_TOKEN="$token" jq -n --arg h "$host" --arg s "$scope" --arg l "$PP_TOKEN_LABEL" \
      '{provider: "forgejo", hostBaseUrl: $h, scopePath: $s, displayName: $l, token: env.PP_ALICE_SCM_TOKEN,
        repositorySelection: "all", repositoryIds: []}')"
    pp_alice POST /users/me/scm-credentials "$body"
    expect_status "Storing the personal token of $PP_ALICE_USER" 201
    id="$(jq -r '.id' <<< "$HTTP_BODY")"
  fi
  env_set PROPR_ALICE_SCM_CREDENTIAL_ID "$id"
}

# Creates the second client with a Forgejo connection to the same host and an enabled organization scope for acme.
# The scope covers acme/shop, so the pull requests of acme/shop are reached by two clients and the PR view offers a
# choice of client. The second client has no review target, webhook or AI connection. alice gets the role ClientViewer
# on it, so she reads the pull requests of acme/shop in one client with ClientUser and in the other with ClientViewer.
# A license given through E2E_PROPR_LICENSE_FILE can allow one client. ProPR then refuses the second client, the seed
# keeps the single client, and the env file holds no PROPR_SECOND_* keys.
ensure_second_client() {
  local tenant_id token client client_id connection connection_id scope scope_id user_id role body key
  tenant_id="$(env_get PROPR_TENANT_ID)"
  token="$(env_get FORGEJO_SERVICE_TOKEN)"

  pp GET /clients
  expect_status "Listing the clients" 200
  client="$(jq -c --arg n "$PP_SECOND_CLIENT_NAME" '[.[] | select(.displayName == $n)][0] // empty' <<< "$HTTP_BODY")"
  client_id="$(jq -r '.id // empty' <<< "${client:-null}")"
  if [ -n "$client_id" ] && [ "$(jq -r '.isActive' <<< "$client")" != "true" ]; then
    # The pull request list leaves out an inactive client, so the refresh and the wait below would not find the pull
    # request. A client that an earlier run or a test deactivated is activated again before it is configured.
    log "Activating the inactive second client $PP_SECOND_CLIENT_NAME"
    pp PATCH "/clients/$client_id" '{"isActive":true}'
    expect_status "Activating the second client" 200
  fi
  if [ -z "$client_id" ]; then
    log "Creating the second ProPR client $PP_SECOND_CLIENT_NAME"
    body="$(jq -n --arg n "$PP_SECOND_CLIENT_NAME" --arg t "$tenant_id" '{displayName: $n, tenantId: $t}')"
    pp POST /clients "$body"
    if [ "$HTTP_STATUS" = "409" ] \
      && jq -e '(.error // "") | startswith("The license in force allows")' <<< "$HTTP_BODY" >/dev/null 2>&1; then
      log "The license allows no second client, so the cross-client scenario is not available: $(jq -r '.error' <<< "$HTTP_BODY")"
      for key in PROPR_SECOND_CLIENT_NAME PROPR_SECOND_CLIENT_ID PROPR_SECOND_CONNECTION_ID PROPR_SECOND_CONNECTION_TOKEN \
        PROPR_SECOND_SCOPE_ID; do
        env_unset "$key"
      done
      return 0
    fi
    expect_status "Creating the second client" 201
    client_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  fi
  env_set PROPR_SECOND_CLIENT_NAME "$PP_SECOND_CLIENT_NAME"
  env_set PROPR_SECOND_CLIENT_ID "$client_id"

  pp GET "/clients/$client_id/provider-connections"
  expect_status "Listing the provider connections of the second client" 200
  connection="$(jq -c --arg h "$FORGEJO_URL" \
    '[(.items? // .)[] | select(.providerFamily == "forgejo" and ((.hostBaseUrl // "") | rtrimstr("/")) == $h)][0] // empty' \
    <<< "$HTTP_BODY")"
  connection_id="$(jq -r '.id // empty' <<< "${connection:-null}")"
  # jq reads the token from its environment, which other local users cannot read, and not from its command line.
  if [ -z "$connection_id" ]; then
    log "Creating the Forgejo connection of the second client to $FORGEJO_URL"
    body="$(PP_FORGEJO_TOKEN="$token" jq -n --arg h "$FORGEJO_URL" \
      '{providerFamily: "forgejo", hostBaseUrl: $h, authenticationKind: "personalAccessToken",
        displayName: "Forgejo (e2e, second client)", secret: env.PP_FORGEJO_TOKEN, isActive: true, storeThreads: false,
        storeDiffs: false}')"
    pp POST "/clients/$client_id/provider-connections" "$body"
    expect_status "Creating the Forgejo connection of the second client" 201
    connection_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  else
    # The stored secret can be an earlier token of the service account, or one changed in the console, and the list
    # does not show it. A reused connection therefore gets the current token of the service account again.
    log "Setting the current token of $FJ_SERVICE_USER on the Forgejo connection of the second client"
    pp PATCH "/clients/$client_id/provider-connections/$connection_id" "$(PP_FORGEJO_TOKEN="$token" jq -n '{secret: env.PP_FORGEJO_TOKEN}')"
    expect_status "Setting the connection secret of the second client" 200
    # ProPR covers a pull request through an active connection only, so a connection that an earlier run or a test
    # deactivated is activated again.
    if [ "$(jq -r '.isActive' <<< "$connection")" != "true" ]; then
      log "Activating the inactive Forgejo connection of the second client"
      pp PATCH "/clients/$client_id/provider-connections/$connection_id" '{"isActive":true}'
      expect_status "Activating the connection of the second client" 200
    fi
  fi
  env_set PROPR_SECOND_CONNECTION_ID "$connection_id"

  pp POST "/clients/$client_id/provider-connections/$connection_id/verify"
  expect_status "Verifying the Forgejo connection of the second client" 200
  [ "$(jq -r '.verificationStatus' <<< "$HTTP_BODY")" = "verified" ] \
    || die "The Forgejo connection of the second client did not verify: $(jq -c '{verificationStatus, lastVerificationError}' <<< "$HTTP_BODY")"

  pp GET "/clients/$client_id/provider-connections/$connection_id/scopes"
  expect_status "Listing the scopes of the second client" 200
  scope="$(jq -c --arg o "$FJ_ORG" '[(.items? // .)[] | select(.externalScopeId == $o)][0] // empty' <<< "$HTTP_BODY")"
  scope_id="$(jq -r '.id // empty' <<< "${scope:-null}")"
  if [ -z "$scope_id" ]; then
    log "Adding the organization scope $FJ_ORG to the Forgejo connection of the second client"
    body="$(jq -n --arg o "$FJ_ORG" --arg p "$FORGEJO_URL/$FJ_ORG" \
      '{scopeType: "organization", externalScopeId: $o, scopePath: $p, displayName: "Acme Corp", isEnabled: true}')"
    pp POST "/clients/$client_id/provider-connections/$connection_id/scopes" "$body"
    expect_status "Adding the scope $FJ_ORG to the second client" 201 200
    scope_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  elif [ "$(jq -r '.isEnabled' <<< "$scope")" != "true" ]; then
    # A scope that an earlier run or a test disabled no longer lists the repository, so the second client would not
    # reach the pull request.
    log "Enabling the disabled scope $FJ_ORG of the second client"
    pp PATCH "/clients/$client_id/provider-connections/$connection_id/scopes/$scope_id" '{"isEnabled":true}'
    expect_status "Enabling the scope $FJ_ORG of the second client" 200
  fi
  env_set PROPR_SECOND_SCOPE_ID "$scope_id"

  # The tests expect Alice to read the second client and to start no review there. The assignment endpoint replaces an
  # existing role, so a role that an earlier run changed is set back to ClientViewer.
  user_id="$(env_get PROPR_ALICE_ID)"
  pp GET "/admin/users/$user_id"
  expect_status "Reading the user $PP_ALICE_USER" 200
  role="$(jq -r --arg c "$client_id" '[(.assignments // [])[] | select(.clientId == $c) | .role][0] // empty' <<< "$HTTP_BODY")"
  if [ "$role" != "clientViewer" ]; then
    log "Giving $PP_ALICE_USER the role ClientViewer on the client $PP_SECOND_CLIENT_NAME (role before: ${role:-none})"
    pp POST "/admin/users/$user_id/clients" "$(jq -n --arg c "$client_id" '{clientId: $c, role: "clientViewer"}')"
    expect_status "Assigning the client role on the second client" 204 200
  fi

  select_list_repositories "$client_id" "$connection_id" "$scope_id"
  wait_for_second_client_index "$client_id"
  log "The second client $client_id reaches $FJ_ORG/shop through the scope $scope_id"
}

# The PR view finds a client through an indexed pull request or a review job of that client. A selection does not fill
# the pull request index, so the seed forces a refresh of the index of the second client and reads the pull request list
# until the open pull request of acme/shop is listed for that client. The list is narrowed to acme/shop and the number of
# the pull request, so the pull request is found however many other pull requests the scope lists. Each read of the
# list queues the refresh of the repositories that are due.
PP_SECOND_CLIENT_INDEX_TIMEOUT=180
wait_for_second_client_index() {
  local client_id="$1" number waited=0
  number="$(env_get FORGEJO_SHOP_OPEN_PR)"
  [ -n "$number" ] || die "The env file holds no FORGEJO_SHOP_OPEN_PR. Seed Forgejo before ProPR."

  log "Refreshing the pull request index of the second client"
  pp POST /pull-requests/refresh "$(jq -n --arg c "$client_id" '{clientId: $c}')"
  expect_status "Refreshing the pull request index of the second client" 200

  while :; do
    pp GET "/pull-requests?clientId=$client_id&repository=$FJ_ORG%2Fshop&search=$number&limit=1000"
    expect_status "Listing the pull requests of the second client" 200
    if jq -e --arg c "$client_id" --arg r "$FJ_ORG/shop" --argjson n "$number" \
      'any(.items[]; .repositoryPath == $r and .number == $n and any(.clients[]; .clientId == $c))' \
      <<< "$HTTP_BODY" >/dev/null; then
      return 0
    fi
    [ "$waited" -lt "$PP_SECOND_CLIENT_INDEX_TIMEOUT" ] \
      || die "The pull request list did not show $FJ_ORG/shop pull request $number for the second client within ${PP_SECOND_CLIENT_INDEX_TIMEOUT}s: $(jq -c '.clients' <<< "$HTTP_BODY")"
    sleep 3
    waited=$((waited + 3))
  done
}

# Creates the AI connection of the client to the mock AI service, verifies and activates it. Its chat model is bound
# to Review default, and the purposes Triage, Verification and the effort tiers fall back to that binding, so every
# review stage of the client calls the mock. Embedding default stays unbound: ProPR stores thread memory as vectors of
# 1536 dimensions, and the mock returns 64. Without the binding, the protocol of each file records a failed memory
# operation, and the review continues without thread memory.
# The configured model of the AI connection and its binding to the purpose Review default, as 'seed' creates them.
PP_AI_MODEL_FIELDS='{remoteModelId: $m, operationKinds: ["chat"], maxContextTokens: 128000,
                     supportsStructuredOutput: true, supportsToolUse: true, reasoningLevels: []}'
PP_AI_BINDING_FIELDS='{purpose: "reviewDefault", remoteModelId: $m}'
# The purposes of the review path. A review uses Review default, the triage of the files, the verification of the
# findings, and the effort tiers, which fall back to Review default only when nothing resolves them.
PP_AI_REVIEW_PURPOSES='["reviewDefault", "reviewTriage", "reviewVerification", "reviewLowEffort", "reviewMediumEffort", "reviewHighEffort"]'

# Prints "yes" when the AI connection in $1 configures the chat model of the seed with tool support and binds it,
# enabled, to the purpose Review default, and "no" otherwise. A chat model of a client needs tool support, so a model
# whose tool support was switched off in the console is restored as well.
ai_connection_has_seed_binding() {
  jq -r --arg m "$PP_AI_CHAT_MODEL" '
    ([.configuredModels[]? | select(.remoteModelId == $m and ((.operationKinds // []) | index("chat"))
       and .supportsToolUse == true)] | first) as $model
    | if $model == null then "no"
      elif ([.purposeBindings[]? | select(.purpose == "reviewDefault" and .isEnabled != false
             and (.remoteModelId == $m or .configuredModelId == $model.id))] | length) > 0 then "yes"
      else "no" end' <<< "$1"
}

# Fails when a purpose of the review path of the client resolves to another AI connection than the one of the seed:
# a logical-model mapping of the client, which takes precedence over the bindings of a connection, names a logical
# model on another connection or a logical model that does not exist, or another active connection binds the purpose.
# Reviews would then call another model than the mock AI service, although the seed reported success.
check_ai_routing() {
  local client_id="$1" connection_id="$2" mappings models connections problems
  pp GET "/clients/$client_id/logical-models/purposes"
  expect_status "Listing the purpose mappings of the client" 200
  mappings="$HTTP_BODY"
  pp GET "/clients/$client_id/logical-models"
  expect_status "Listing the logical models of the client" 200
  models="$HTTP_BODY"
  pp GET "/clients/$client_id/ai-connections"
  expect_status "Listing the AI connections" 200
  connections="$HTTP_BODY"
  problems="$(jq -rn --argjson mappings "$mappings" --argjson models "$models" --argjson connections "$connections" \
    --argjson purposes "$PP_AI_REVIEW_PURPOSES" --arg c "$connection_id" '
    def routed: .purpose as $p | any($purposes[]; . == $p);
    (($mappings | (.items? // .))[] | select(routed) as $mapping
      | ([($models | (.items? // .))[] | select((.name | ascii_downcase) == ($mapping.logicalModelName | ascii_downcase))]
         | first) as $model
      | if $model == null then
          "The purpose \($mapping.purpose) maps to the logical model \($mapping.logicalModelName), which does not exist."
        elif $model.connectionId != $c then
          "The purpose \($mapping.purpose) maps to the logical model \($mapping.logicalModelName) on the AI connection \($model.connectionId)."
        else empty end),
    (($connections | (.items? // .))[] | select(.id != $c and .isActive == true) as $other
      | $other.purposeBindings[]? | select(.isEnabled != false and routed)
      | "The active AI connection \($other.displayName) binds the purpose \(.purpose).")')"
  [ -z "$problems" ] && return 0
  printf '%s\n' "$problems" >&2
  die "Reviews of the client $PP_CLIENT_NAME would not use the AI connection \"$PP_AI_CONNECTION_NAME\" to the mock AI service. Remove the mappings or bindings above in the console (AI Providers, Purposes and Logical models) and run 'seed' again."
}

ensure_ai_connection() {
  local client_id url token connection connection_id body
  if [ "$E2E_MOCK_AI" = "0" ]; then
    log "E2E_MOCK_AI=0, so the client gets no AI connection to the mock AI service"
    return 0
  fi
  url="$(env_get MOCK_AI_URL)"
  if [ -z "$url" ] || ! resource_exists container "$MOCK_AI_CONTAINER"; then
    log "The environment runs no mock AI service, so the client gets no AI connection"
    return 0
  fi
  wait_for_mock_ai "$url" 60
  client_id="$(env_get PROPR_CLIENT_ID)"
  token="$(env_get MOCK_AI_BEARER_TOKEN)"
  [ -n "$token" ] || die "The env file holds no MOCK_AI_BEARER_TOKEN. Run 'up' to start the mock AI service."

  pp GET "/clients/$client_id/ai-connections"
  expect_status "Listing the AI connections" 200
  connection="$(jq -c --arg n "$PP_AI_CONNECTION_NAME" '[(.items? // .)[] | select(.displayName == $n)][0] // empty' \
    <<< "$HTTP_BODY")"
  connection_id="$(jq -r '.id // empty' <<< "${connection:-null}")"
  # jq reads the token from its environment, which other local users cannot read, and not from its command line.
  if [ -z "$connection_id" ]; then
    log "Creating the AI connection of the client to the mock AI service at $url"
    body="$(PP_AI_TOKEN="$token" jq -n --arg n "$PP_AI_CONNECTION_NAME" --arg p "$PP_AI_PROVIDER" --arg u "$url" \
      --arg m "$PP_AI_CHAT_MODEL" \
      "{displayName: \$n, providerKind: \$p, baseUrl: \$u, auth: {mode: (\$p + \":ApiKey\"), apiKey: env.PP_AI_TOKEN},
        configuredModels: [$PP_AI_MODEL_FIELDS], purposeBindings: [$PP_AI_BINDING_FIELDS]}")"
    pp POST "/clients/$client_id/ai-connections" "$body"
    expect_status "Creating the AI connection" 201
    connection_id="$(jq -r '.id' <<< "$HTTP_BODY")"
  else
    # The stored credential can be an earlier token of the mock AI service, or one changed in the console, and the list
    # does not show it. A reused connection therefore gets the base URL and the token of the env file again. ProPR
    # refuses a new base URL without the credential, so both change together.
    log "Setting the base URL $url and the bearer token of the env file on the AI connection $connection_id"
    body="$(PP_AI_TOKEN="$token" jq -n --arg p "$PP_AI_PROVIDER" --arg u "$url" \
      '{baseUrl: $u, auth: {mode: ($p + ":ApiKey"), apiKey: env.PP_AI_TOKEN}}')"
    pp PATCH "/clients/$client_id/ai-connections/$connection_id" "$body"
    expect_status "Setting the base URL and the credential of the AI connection" 200
  fi
  # A model or a binding that was removed or changed in the console is restored. The seed owns this connection, so
  # the update replaces its models and bindings with the ones the seed creates.
  if [ -n "$connection" ] && [ "$(ai_connection_has_seed_binding "$connection")" != "yes" ]; then
    log "Restoring the model $PP_AI_CHAT_MODEL and its binding to Review default on the AI connection $connection_id"
    body="$(jq -n --arg m "$PP_AI_CHAT_MODEL" \
      "{configuredModels: [$PP_AI_MODEL_FIELDS], purposeBindings: [$PP_AI_BINDING_FIELDS]}")"
    pp PATCH "/clients/$client_id/ai-connections/$connection_id" "$body"
    expect_status "Restoring the model and the binding of the AI connection" 200
  fi
  env_set PROPR_AI_CONNECTION_ID "$connection_id"

  # ProPR activates a connection only after a verification since its last change.
  pp POST "/clients/$client_id/ai-connections/$connection_id/verify"
  expect_status "Verifying the AI connection" 200
  [ "$(jq -r '.status' <<< "$HTTP_BODY")" = "verified" ] \
    || die "The AI connection did not verify: $(jq -c '{status, failureCategory, summary, actionHint}' <<< "$HTTP_BODY"). An API started before the CA of the mock AI service existed does not trust it; run 'restart'."
  pp POST "/clients/$client_id/ai-connections/$connection_id/activate"
  expect_status "Activating the AI connection" 200
  check_ai_routing "$client_id" "$connection_id"
  log "The AI connection $connection_id to the mock AI service verifies, is active, and serves the review purposes of the client"
  ensure_chat_model "$client_id" "$connection_id"
}

# ensure_chat_model <client id> <AI connection id>: replaces the chat settings of the client with one defined state: the
# chat model of the seed is the single chat model and the default, and the chat scope covers every SCM scope and every
# ProCursor source. The seed writes this state on every run and does not carry stored settings over. The API of the
# environment runs with CHAT_ALLOWED_BY_DEFAULT=true, so the System tenant allows chat. Before the write, the seed reads
# whether ProPR accepts the model as a chat model, and it fails with the reason of ProPR when it does not.
ensure_chat_model() {
  local client_id="$1" connection_id="$2" model_id candidate body
  pp GET "/clients/$client_id/ai-connections"
  expect_status "Listing the AI connections" 200
  model_id="$(jq -r --arg c "$connection_id" --arg m "$PP_AI_CHAT_MODEL" \
    '[(.items? // .)[] | select(.id == $c) | .configuredModels[]? | select(.remoteModelId == $m) | .id][0] // empty' \
    <<< "$HTTP_BODY")"
  [ -n "$model_id" ] || die "The AI connection $connection_id has no configured model $PP_AI_CHAT_MODEL."

  pp GET "/clients/$client_id/chat/settings"
  expect_status "Reading the chat settings of the client" 200
  [ "$(jq -r '.chatAllowed' <<< "$HTTP_BODY")" = "true" ] \
    || die "The tenant of the client $PP_CLIENT_NAME does not allow chat. An API started without CHAT_ALLOWED_BY_DEFAULT=true does not allow it; run 'restart'."
  candidate="$(jq -c --arg m "$model_id" '[.models[]? | select(.configuredModelId == $m)][0] // empty' <<< "$HTTP_BODY")"
  [ -n "$candidate" ] || die "The chat settings of the client $PP_CLIENT_NAME do not list the model $PP_AI_CHAT_MODEL."
  [ "$(jq -r '.selectable' <<< "$candidate")" = "true" ] \
    || die "The model $PP_AI_CHAT_MODEL cannot be a chat model of the client $PP_CLIENT_NAME: $(jq -r '.reason // "ProPR gave no reason."' <<< "$candidate")"

  body="$(jq -cn --arg m "$model_id" '{
      models: [{configuredModelId: $m, isDefault: true, reasoningLevel: null}],
      scope: {scmScopeMode: "all", scmScopes: [], proCursorSourceMode: "all", proCursorSourceIds: []}
    }')"
  pp PUT "/clients/$client_id/chat/settings" "$body"
  expect_status "Replacing the chat settings of the client" 200
  log "Replaced the chat settings of the client $PP_CLIENT_NAME: $PP_AI_CHAT_MODEL is the single chat model and the default, and the chat scope covers every SCM scope and every ProCursor source"
}

seed_propr() {
  local admin_token
  wait_for_http "The API" "$API_URL/livez" 60
  env_set PROPR_API_URL "$API_URL"
  env_set PROPR_UI_URL "$UI_URL"

  admin_token="$(propr_login "$(env_get PROPR_ADMIN_USER)" "$(env_get PROPR_ADMIN_PASSWORD)")"
  PP_ACCESS_TOKEN="$admin_token"
  ensure_propr_pat PROPR_ADMIN_PAT "$admin_token"
  # A throwaway installation sends no usage statistics. Only a Community installation can switch them off, so a
  # licensed one answers 409.
  pp PATCH /admin/usage-statistics '{"enabled":false}'
  expect_status "Switching off usage statistics" 200 204 409
  activate_license_if_given

  ensure_client
  ensure_connection
  ensure_scope
  ensure_reviewer_identity
  check_discovery
  select_list_repositories "$(env_get PROPR_CLIENT_ID)" "$(env_get PROPR_CONNECTION_ID)" "$(env_get PROPR_SCOPE_ID)"
  ensure_review_target_or_webhook
  ensure_alice
  ensure_alice_personal_token
  ensure_ai_connection
  ensure_second_client
  log "ProPR seeded: client $(env_get PROPR_CLIENT_ID), connection $(env_get PROPR_CONNECTION_ID), second client $(env_get PROPR_SECOND_CLIENT_ID | grep . || echo none)"
}
