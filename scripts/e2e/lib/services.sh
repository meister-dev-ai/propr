#!/usr/bin/env bash
# Starting and stopping the containers and processes of the environment. Sourced by hub-env.sh after common.sh.

container_state() {
  podman inspect --format '{{.State.Status}}' "$1" 2>/dev/null || true
}

# Prints the value of an environment variable with which a container was created, or nothing when the container does
# not set it. The value can be a secret, so callers compare it and do not print it.
container_env_value() {
  local container="$1" name="$2"
  podman inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$container" 2>/dev/null \
    | awk -v prefix="$name=" 'index($0, prefix) == 1 { print substr($0, length(prefix) + 1); exit }' || true
}

# --- Ownership ---------------------------------------------------------------------------------------------------

# Prints the state directory that a container or volume records in its label, or nothing when it records none.
recorded_state_dir() {
  local kind="$1" name="$2" labels=".Labels"
  [ "$kind" = "container" ] && labels=".Config.Labels"
  podman "$kind" inspect --format "{{ index $labels \"$E2E_STATE_LABEL\" }}" "$name" 2>/dev/null | sed 's/^<no value>$//'
}

# Fails when a container or volume of the environment belongs to another state directory. The containers and
# volumes have fixed names, so without the check a command with another E2E_STATE_DIR would reuse or remove the
# containers and the data of the environment that created them. Containers and volumes created before the label was
# introduced record no state directory; they belong to the default state directory of the repository of this script.
# resource_exists <container|volume> <name>: podman exits with 0 when the resource exists and with 1 when it does not.
# Any other status, also that of a missing podman, stops the script, so that a failed check cannot read as an absent
# resource and 'down' cannot delete the state of containers and volumes that still exist.
resource_exists() {
  local kind="$1" name="$2" rc=0
  podman "$kind" exists "$name" 2>/dev/null || rc=$?
  case "$rc" in
    0) return 0 ;;
    1) return 1 ;;
    *) die "podman could not check whether the $kind $name exists (exit status $rc)." ;;
  esac
}

require_owned() {
  local kind="$1" name="$2" owner
  resource_exists "$kind" "$name" || return 0
  owner="$(recorded_state_dir "$kind" "$name")"
  owner="${owner:-$E2E_DEFAULT_STATE_DIR}"
  [ "$owner" = "$E2E_STATE_DIR" ] \
    || die "The $kind $name belongs to the environment in $owner. Run the command with E2E_STATE_DIR=$owner, or run 'down' with that state directory first."
}

require_owned_resources() {
  require_owned container "$FORGEJO_CONTAINER"
  require_owned container "$DB_CONTAINER"
  require_owned container "$MOCK_AI_CONTAINER"
  require_owned volume "$FORGEJO_VOLUME"
  require_owned volume "$DB_VOLUME"
}

# Creates a volume labelled with the state directory, unless it exists.
ensure_volume() {
  resource_exists volume "$1" && return 0
  podman volume create --label "$E2E_STATE_LABEL=$E2E_STATE_DIR" "$1" >/dev/null
}

# Fails when an existing container publishes another host port than the configured one. Podman keeps the port of a
# container from its creation, so the environment would wait on a port at which nothing answers.
require_published_port() {
  local container="$1" container_port="$2" expected="$3" variable="$4" published
  published="$(podman inspect --format "{{ (index (index .HostConfig.PortBindings \"$container_port/tcp\") 0).HostPort }}" "$container" 2>/dev/null || true)"
  if [ -z "$published" ] || [ "$published" = "$expected" ]; then
    return 0
  fi
  die "The container $container publishes port $published, not $expected. Set $variable=$published, or run 'down' and 'up' to create the containers with port $expected."
}

# --- Forgejo -----------------------------------------------------------------------------------------------------

# Prints the address at which a container of the Forgejo image reaches the host. A throwaway container reads it, because
# the Forgejo container needs it in its environment when it is created.
probe_container_host_address() {
  podman run --rm --entrypoint getent "$E2E_FORGEJO_IMAGE" hosts host.containers.internal 2>/dev/null \
    | awk 'NR == 1 { print $1 }' || true
}

# Prints the webhook allow list of Forgejo: private and loopback addresses, public addresses, and the address at which
# the containers reach the host. Podman can take that address from the link-local range, which none of the built-in
# names of Forgejo covers, so the list names it as a single-address CIDR. The recorded address serves when the probe
# finds none.
forgejo_allowed_hosts() {
  local address list='private,loopback,external'
  address="$(probe_container_host_address)"
  [ -n "$address" ] || address="$(env_get E2E_CONTAINER_HOST_ADDRESS)"
  case "$address" in
    '') log "The address at which the containers reach the host is unknown, so the webhook allow list of Forgejo does not name it" ;;
    *:*) list="$list,$address/128" ;;
    *) list="$list,$address/32" ;;
  esac
  printf '%s' "$list"
}

start_forgejo() {
  local state allowed_hosts current
  state="$(container_state "$FORGEJO_CONTAINER")"
  [ -z "$state" ] || require_published_port "$FORGEJO_CONTAINER" 3000 "$E2E_FORGEJO_PORT" E2E_FORGEJO_PORT
  # The webhook allow list admits the addresses at which Forgejo can deliver to the API on the host.
  allowed_hosts="$(forgejo_allowed_hosts)"
  # Forgejo reads the allow list from the environment of its container, which podman fixes at creation. A container
  # created with another list, such as one from before the list named the host address, is created again. The data
  # stays in the volume. When the host address is unknown, the list names no address and the container stays as it is.
  if [ -n "$state" ] && [ "$allowed_hosts" != 'private,loopback,external' ]; then
    current="$(container_env_value "$FORGEJO_CONTAINER" FORGEJO__webhook__ALLOWED_HOST_LIST)"
    if [ "$current" != "$allowed_hosts" ]; then
      log "Creating the Forgejo container $FORGEJO_CONTAINER again, because its webhook allow list is '$current', not '$allowed_hosts'; the data stays in the volume $FORGEJO_VOLUME"
      podman rm -f "$FORGEJO_CONTAINER" >/dev/null
      state=""
    fi
  fi
  if [ "$state" = "running" ]; then
    log "Forgejo container $FORGEJO_CONTAINER already runs"
  elif [ -n "$state" ]; then
    log "Starting the existing Forgejo container $FORGEJO_CONTAINER"
    podman start "$FORGEJO_CONTAINER" >/dev/null
  else
    port_in_use "$E2E_FORGEJO_PORT" && die "Port $E2E_FORGEJO_PORT is in use by another process."
    log "Creating the Forgejo container $FORGEJO_CONTAINER from $E2E_FORGEJO_IMAGE"
    ensure_volume "$FORGEJO_VOLUME"
    podman run -d --name "$FORGEJO_CONTAINER" \
      --label "$E2E_PREFIX=1" \
      --label "$E2E_STATE_LABEL=$E2E_STATE_DIR" \
      -p "127.0.0.1:$E2E_FORGEJO_PORT:3000" \
      -v "$FORGEJO_VOLUME:/var/lib/gitea" \
      -e FORGEJO__database__DB_TYPE=sqlite3 \
      -e FORGEJO__security__INSTALL_LOCK=true \
      -e FORGEJO__server__DOMAIN=localhost \
      -e FORGEJO__server__HTTP_PORT=3000 \
      -e "FORGEJO__server__ROOT_URL=$FORGEJO_URL/" \
      -e FORGEJO__server__DISABLE_SSH=true \
      -e FORGEJO__server__START_SSH_SERVER=false \
      -e FORGEJO__server__OFFLINE_MODE=true \
      -e FORGEJO__mailer__ENABLED=false \
      -e FORGEJO__service__DISABLE_REGISTRATION=true \
      -e FORGEJO__service__REQUIRE_SIGNIN_VIEW=false \
      -e FORGEJO__repository__DEFAULT_BRANCH=main \
      -e "FORGEJO__webhook__ALLOWED_HOST_LIST=$allowed_hosts" \
      -e FORGEJO__log__LEVEL=Warn \
      "$E2E_FORGEJO_IMAGE" >/dev/null
  fi
  wait_for_http "Forgejo" "$FORGEJO_URL/api/v1/version" 120
  log "Forgejo answers on $FORGEJO_URL"
}

# --- PostgreSQL --------------------------------------------------------------------------------------------------

start_database() {
  local state password waited=0
  password="$(env_secret E2E_DB_PASSWORD)"
  state="$(container_state "$DB_CONTAINER")"
  [ -z "$state" ] || require_published_port "$DB_CONTAINER" 5432 "$E2E_DB_PORT" E2E_DB_PORT
  if [ "$state" = "running" ]; then
    log "PostgreSQL container $DB_CONTAINER already runs"
  elif [ -n "$state" ]; then
    log "Starting the existing PostgreSQL container $DB_CONTAINER"
    podman start "$DB_CONTAINER" >/dev/null
  else
    port_in_use "$E2E_DB_PORT" && die "Port $E2E_DB_PORT is in use by another process."
    log "Creating the PostgreSQL container $DB_CONTAINER from $E2E_DB_IMAGE"
    ensure_volume "$DB_VOLUME"
    podman run -d --name "$DB_CONTAINER" \
      --label "$E2E_PREFIX=1" \
      --label "$E2E_STATE_LABEL=$E2E_STATE_DIR" \
      -p "127.0.0.1:$E2E_DB_PORT:5432" \
      -v "$DB_VOLUME:/var/lib/postgresql/data" \
      -e POSTGRES_USER=propr \
      -e "POSTGRES_PASSWORD=$password" \
      -e POSTGRES_DB=propr \
      "$E2E_DB_IMAGE" >/dev/null
  fi
  # The entrypoint first runs a server on the socket only, to initialise the cluster. A TCP check passes only once
  # the final server accepts connections.
  until podman exec "$DB_CONTAINER" pg_isready -q -h 127.0.0.1 -U propr -d propr 2>/dev/null; do
    [ "$waited" -lt 90 ] || die "PostgreSQL did not become ready within 90s. See: podman logs $DB_CONTAINER"
    sleep 1
    waited=$((waited + 1))
  done
  env_set E2E_DB_CONNECTION_STRING "Host=127.0.0.1;Port=$E2E_DB_PORT;Database=propr;Username=propr;Password=$password"
  log "PostgreSQL answers on 127.0.0.1:$E2E_DB_PORT"
}

# --- Mock AI service ---------------------------------------------------------------------------------------------

# Prints the checkout of propr-mock-ai to build the image from: E2E_MOCK_AI_SOURCE, else the directory propr-mock-ai
# next to the main checkout of this repository. A worktree of this repository lies elsewhere, so the main checkout is
# found through the shared Git directory.
mock_ai_source_dir() {
  local common_dir
  if [ -n "${E2E_MOCK_AI_SOURCE:-}" ]; then
    printf '%s' "$E2E_MOCK_AI_SOURCE"
    return 0
  fi
  common_dir="$(git -C "$E2E_SCRIPT_REPO" rev-parse --path-format=absolute --git-common-dir 2>/dev/null)" \
    || common_dir="$E2E_SCRIPT_REPO/.git"
  printf '%s/propr-mock-ai' "$(dirname -- "$(dirname -- "$common_dir")")"
}

# Prints the commit of a checkout of propr-mock-ai, or nothing when the directory is no Git checkout.
mock_ai_source_commit() {
  git -C "$1" rev-parse --verify HEAD 2>/dev/null || true
}

# Prints the commit that the image records in its label, or nothing when it records none.
mock_ai_image_commit() {
  podman image inspect --format "{{ index .Labels \"$E2E_MOCK_AI_COMMIT_LABEL\" }}" "$E2E_MOCK_AI_IMAGE" 2>/dev/null \
    | sed 's/^<no value>$//'
}

# Builds the image of the mock AI service when it is missing, when the checkout has another commit than the image
# records in its label, and on every call while the checkout has uncommitted changes. The label holds the commit, with
# the suffix -dirty for a build from uncommitted changes, so the next build from a clean checkout replaces it. With
# skip_build=1 ('--skip-build'), an existing image stays, and a missing image stops the command, because it builds
# nothing. The image build compiles .NET, so it queues behind the same lock as the API build.
build_mock_ai_image() {
  local skip_build="${1:-0}" source commit="" label="" built reason rc=0 lock_dir label_args=()
  source="$(mock_ai_source_dir)"
  if podman image exists "$E2E_MOCK_AI_IMAGE"; then
    [ "$skip_build" = "1" ] && return 0
    if [ ! -f "$source/Dockerfile" ]; then
      log "Keeping the image $E2E_MOCK_AI_IMAGE, because $source has no Dockerfile to compare it with"
      return 0
    fi
    commit="$(mock_ai_source_commit "$source")"
    if [ -z "$commit" ]; then
      log "Keeping the image $E2E_MOCK_AI_IMAGE, because $source is no Git checkout whose commit could be compared"
      return 0
    fi
    built="$(mock_ai_image_commit)"
    if [ -n "$(git -C "$source" status --porcelain 2>/dev/null)" ]; then
      reason="$source has uncommitted changes, so the image is built again on every start"
    elif [ "$built" = "$commit" ]; then
      return 0
    else
      reason="the image was built from ${built:-an unrecorded commit}, and $source is at $commit"
    fi
  else
    [ "$skip_build" != "1" ] \
      || die "The image $E2E_MOCK_AI_IMAGE does not exist, and --skip-build builds no image. Run the command without --skip-build to build it."
    [ -f "$source/Dockerfile" ] \
      || die "The image $E2E_MOCK_AI_IMAGE does not exist, and $source has no Dockerfile to build it from. Set E2E_MOCK_AI_SOURCE to a checkout of propr-mock-ai, or E2E_MOCK_AI=0 to start the environment without the mock AI service."
    commit="$(mock_ai_source_commit "$source")"
    reason="the image does not exist"
    [ -z "$commit" ] || [ -z "$(git -C "$source" status --porcelain 2>/dev/null)" ] \
      || reason="the image does not exist, and $source has uncommitted changes"
  fi
  if [ -n "$commit" ]; then
    label="$commit"
    [ -z "$(git -C "$source" status --porcelain 2>/dev/null)" ] || label="$commit-dirty"
    label_args=(--label "$E2E_MOCK_AI_COMMIT_LABEL=$label")
  fi
  lock_dir="$(dirname "$E2E_BUILD_LOCK")"
  mkdir -p "$lock_dir"
  log "Building the image $E2E_MOCK_AI_IMAGE from $source, because $reason (waits for the shared build lock $E2E_BUILD_LOCK; log: $E2E_LOG_DIR/mock-ai-build.log)"
  flock -o -w 1800 "$E2E_BUILD_LOCK" podman build "${label_args[@]}" -t "$E2E_MOCK_AI_IMAGE" "$source" \
    > "$E2E_LOG_DIR/mock-ai-build.log" 2>&1 || rc=$?
  if [ "$rc" -ne 0 ]; then
    tail -n 30 "$E2E_LOG_DIR/mock-ai-build.log" >&2
    die "The image build of the mock AI service failed (exit $rc). See $E2E_LOG_DIR/mock-ai-build.log"
  fi
}

# Creates a local CA and a server certificate for localhost, 127.0.0.1 and ::1, at which the API reaches the service.
# The CA key stays in the state directory. The container mounts the directory tls, which holds the server certificate
# and its key alone. A CA or a server certificate that expires within 30 days, or that openssl cannot read, is created
# again. A new CA also writes E2E_MOCK_AI_API_RESTART_MARKER, which start_api removes. Sets MOCK_AI_CERTIFICATE_CREATED
# to 1 when it wrote a new server certificate.
ensure_mock_ai_certificates() {
  local dir="$E2E_MOCK_AI_DIR" config
  MOCK_AI_CERTIFICATE_CREATED=0
  mkdir -p "$dir/tls"
  chmod 700 "$dir" "$dir/tls"
  config="$dir/openssl.cnf"
  cat > "$config" <<'EOF'
[req]
distinguished_name = dn
prompt = no

[dn]
CN = ProPR hub e2e mock AI

[ca_ext]
basicConstraints = critical, CA:TRUE, pathlen:0
keyUsage = critical, keyCertSign, cRLSign
subjectKeyIdentifier = hash

[server_ext]
basicConstraints = critical, CA:FALSE
keyUsage = critical, digitalSignature
extendedKeyUsage = serverAuth
subjectAltName = DNS:localhost, IP:127.0.0.1, IP:::1
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid
EOF
  if [ -s "$dir/ca.crt" ] && ! openssl x509 -checkend 2592000 -noout -in "$dir/ca.crt" >/dev/null 2>&1; then
    log "The CA of the mock AI service expires within 30 days or cannot be read; creating it again"
    rm -f "$dir/ca.crt" "$dir/ca.key"
  fi
  if [ ! -s "$dir/ca.crt" ] || [ ! -s "$dir/ca.key" ]; then
    log "Creating the local CA of the mock AI service in $dir"
    rm -f "$dir/tls/server.crt"
    (
      umask 077
      openssl req -x509 -config "$config" -extensions ca_ext -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes \
        -keyout "$dir/ca.key" -out "$dir/ca.crt" -days 3650 -subj "/CN=ProPR hub e2e mock AI CA" 2>/dev/null
    ) || die "openssl could not create the CA of the mock AI service."
    : > "$E2E_MOCK_AI_API_RESTART_MARKER"
  fi
  if [ -s "$dir/tls/server.crt" ] && ! openssl x509 -checkend 2592000 -noout -in "$dir/tls/server.crt" >/dev/null 2>&1; then
    log "The server certificate of the mock AI service expires within 30 days or cannot be read; creating it again"
    rm -f "$dir/tls/server.crt"
  fi
  if [ ! -s "$dir/tls/server.crt" ] || [ ! -s "$dir/tls/server.key" ]; then
    log "Creating the server certificate of the mock AI service"
    (
      umask 077
      openssl req -new -config "$config" -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes \
        -keyout "$dir/tls/server.key" -out "$dir/server.csr" -subj "/CN=localhost" 2>/dev/null \
        && openssl x509 -req -in "$dir/server.csr" -CA "$dir/ca.crt" -CAkey "$dir/ca.key" \
          -set_serial "0x$(openssl rand -hex 16)" -days 825 -extfile "$config" -extensions server_ext \
          -out "$dir/tls/server.crt" 2>/dev/null
    ) || die "openssl could not create the server certificate of the mock AI service."
    rm -f "$dir/server.csr"
    MOCK_AI_CERTIFICATE_CREATED=1
  fi
  chmod 600 "$dir/ca.crt" "$dir/ca.key" "$dir/tls/server.crt" "$dir/tls/server.key" "$config"
}

# Prints the podman options under which the service can read the certificate files, which only the owner may read.
# Rootless podman maps the owner to root in the container. keep-id maps the owner to the user the image runs as.
mock_ai_user_options() {
  local user uid gid
  if [ "$(podman info --format '{{.Host.Security.Rootless}}' 2>/dev/null)" != "true" ]; then
    printf '%s\n' --user "$(id -u):$(id -g)"
    return 0
  fi
  user="$(podman image inspect --format '{{.Config.User}}' "$E2E_MOCK_AI_IMAGE" 2>/dev/null || true)"
  if [[ "$user" =~ ^([0-9]+)(:([0-9]+))?$ ]]; then
    uid="${BASH_REMATCH[1]}"
    gid="${BASH_REMATCH[3]:-$uid}"
    printf '%s\n' "--userns=keep-id:uid=$uid,gid=$gid"
  else
    printf '%s\n' --userns=keep-id --user "$(id -u):$(id -g)"
  fi
}

# Waits until the service answers over HTTPS with a certificate of the local CA. A request without the bearer token
# is refused with 401, which shows that TLS and the service work. A request with the bearer token of the env file then
# succeeds, which shows that the service accepts the token that the seed stores in the AI connection. curl reads the
# token from a configuration file that only the owner can read, not from its command line.
wait_for_mock_ai() {
  local url="$1" timeout="$2" waited=0 code="" authorized="" config
  config="$(mktemp -p "$E2E_TMP_DIR")"
  {
    printf 'url = %s\n' "$(curl_config_quote "$url/models")"
    printf 'header = %s\n' "$(curl_config_quote "Authorization: Bearer $(env_get MOCK_AI_BEARER_TOKEN)")"
    printf 'cacert = %s\n' "$(curl_config_quote "$E2E_MOCK_AI_DIR/ca.crt")"
  } > "$config"
  while [ "$waited" -lt "$timeout" ]; do
    code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 --cacert "$E2E_MOCK_AI_DIR/ca.crt" "$url/models" 2>/dev/null || true)"
    if [ "$code" = "401" ]; then
      authorized="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 -K "$config" 2>/dev/null || true)"
      case "$authorized" in
        2??)
          rm -f "$config"
          return 0
          ;;
        401 | 403)
          rm -f "$config"
          die "The mock AI service refuses the bearer token MOCK_AI_BEARER_TOKEN of $E2E_ENV_FILE (HTTP $authorized). Run 'down' and 'up' to create the container with the token of the env file."
          ;;
      esac
    fi
    if [ "$(container_state "$MOCK_AI_CONTAINER")" != "running" ]; then
      rm -f "$config"
      die "The mock AI container $MOCK_AI_CONTAINER does not run. See: podman logs $MOCK_AI_CONTAINER"
    fi
    sleep 1
    waited=$((waited + 1))
  done
  rm -f "$config"
  die "The mock AI service did not answer at $url with a certificate of $E2E_MOCK_AI_DIR/ca.crt and the bearer token of the env file within ${timeout}s (last HTTP status without the token $code, with the token ${authorized:-none})."
}

# Starts the mock AI service. skip_build=1 ('--skip-build') keeps an existing image; see build_mock_ai_image.
start_mock_ai() {
  local skip_build="${1:-0}" state user_options=() env_file
  state="$(container_state "$MOCK_AI_CONTAINER")"
  [ -z "$state" ] || require_published_port "$MOCK_AI_CONTAINER" 8443 "$E2E_MOCK_AI_PORT" E2E_MOCK_AI_PORT
  [ -d "$E2E_MOCK_AI_SCRIPTS_DIR" ] || die "The directory $E2E_MOCK_AI_SCRIPTS_DIR with the scripts of the mock AI service does not exist."
  env_secret MOCK_AI_BEARER_TOKEN 32 >/dev/null
  # The image is built before the certificates, because a failed build ends the script, and a certificate created before
  # it would leave the existing container with the earlier certificate at the next start.
  build_mock_ai_image "$skip_build"
  ensure_mock_ai_certificates
  # A container from an earlier image keeps that image, so it is created again from the current one.
  if [ -n "$state" ] \
    && [ "$(podman container inspect --format '{{.Image}}' "$MOCK_AI_CONTAINER" 2>/dev/null)" != "$(podman image inspect --format '{{.Id}}' "$E2E_MOCK_AI_IMAGE" 2>/dev/null)" ]; then
    log "Removing the mock AI container $MOCK_AI_CONTAINER, which runs an earlier image than $E2E_MOCK_AI_IMAGE"
    podman rm -f "$MOCK_AI_CONTAINER" >/dev/null
    state=""
  fi
  # The script directory is mounted at the creation of the container, so a container that mounts another directory, or
  # none, is created again. A worktree of this repository has its own script directory. The mount carries the shared
  # SELinux label, because environments with other prefixes can mount the same directory at the same time.
  if [ -n "$state" ] \
    && [ "$(podman container inspect --format "{{ index .Config.Labels \"$E2E_MOCK_AI_SCRIPTS_LABEL\" }}" "$MOCK_AI_CONTAINER" 2>/dev/null | sed 's/^<no value>$//')" != "$E2E_MOCK_AI_SCRIPTS_DIR" ]; then
    log "Removing the mock AI container $MOCK_AI_CONTAINER, which does not mount the scripts of $E2E_MOCK_AI_SCRIPTS_DIR"
    podman rm -f "$MOCK_AI_CONTAINER" >/dev/null
    state=""
  fi
  # The service reads its certificate at start, so a container from before a new certificate is created again.
  if [ -n "$state" ] && [ "$MOCK_AI_CERTIFICATE_CREATED" = "1" ]; then
    log "Removing the mock AI container $MOCK_AI_CONTAINER, which serves an earlier certificate"
    podman rm -f "$MOCK_AI_CONTAINER" >/dev/null
    state=""
  fi
  # The container holds the bearer token from its creation. A container with another token than the env file, such as
  # one from before the env file was created again, refuses the token that the seed stores, so it is created again.
  if [ -n "$state" ] && [ "$(container_env_value "$MOCK_AI_CONTAINER" MOCK_AI_BEARER_TOKEN)" != "$(env_get MOCK_AI_BEARER_TOKEN)" ]; then
    log "Removing the mock AI container $MOCK_AI_CONTAINER, which holds another bearer token than $E2E_ENV_FILE"
    podman rm -f "$MOCK_AI_CONTAINER" >/dev/null
    state=""
  fi
  if [ "$state" = "running" ]; then
    log "Mock AI container $MOCK_AI_CONTAINER already runs"
  elif [ -n "$state" ]; then
    log "Starting the existing mock AI container $MOCK_AI_CONTAINER"
    podman start "$MOCK_AI_CONTAINER" >/dev/null
  else
    port_in_use "$E2E_MOCK_AI_PORT" && die "Port $E2E_MOCK_AI_PORT is in use by another process."
    mapfile -t user_options < <(mock_ai_user_options)
    # The bearer token reaches podman in a file that only the owner can read, not on its command line.
    env_file="$E2E_MOCK_AI_DIR/container.env"
    (
      umask 077
      {
        printf 'MOCK_AI_BEARER_TOKEN=%s\n' "$(env_get MOCK_AI_BEARER_TOKEN)"
        printf 'ASPNETCORE_Kestrel__Certificates__Default__Path=/certs/server.crt\n'
        printf 'ASPNETCORE_Kestrel__Certificates__Default__KeyPath=/certs/server.key\n'
        printf 'MOCK_AI_SCRIPTS_DIR=/scripts\n'
      } > "$env_file"
    )
    log "Creating the mock AI container $MOCK_AI_CONTAINER from $E2E_MOCK_AI_IMAGE with the scripts of $E2E_MOCK_AI_SCRIPTS_DIR"
    podman run -d --name "$MOCK_AI_CONTAINER" \
      --label "$E2E_PREFIX=1" \
      --label "$E2E_STATE_LABEL=$E2E_STATE_DIR" \
      --label "$E2E_MOCK_AI_SCRIPTS_LABEL=$E2E_MOCK_AI_SCRIPTS_DIR" \
      -p "127.0.0.1:$E2E_MOCK_AI_PORT:8443" \
      --env-file "$env_file" \
      -v "$E2E_MOCK_AI_DIR/tls:/certs:ro,Z" \
      -v "$E2E_MOCK_AI_SCRIPTS_DIR:/scripts:ro,z" \
      "${user_options[@]}" \
      "$E2E_MOCK_AI_IMAGE" >/dev/null
  fi
  env_set MOCK_AI_URL "$MOCK_AI_URL"
  env_set MOCK_AI_CA_FILE "$E2E_MOCK_AI_DIR/ca.crt"
  wait_for_mock_ai "$MOCK_AI_URL" 60
  log "The mock AI service answers on $MOCK_AI_URL"
}

# Prints the CA file that OpenSSL reads by default, or the one SSL_CERT_FILE of the calling shell names.
system_ca_file() {
  local candidate openssl_dir
  openssl_dir="$(openssl version -d 2>/dev/null | sed -n 's/^OPENSSLDIR: "\(.*\)"$/\1/p')"
  for candidate in "${SSL_CERT_FILE:-}" "${openssl_dir:+$openssl_dir/cert.pem}" /etc/ssl/certs/ca-certificates.crt \
    /etc/pki/tls/certs/ca-bundle.crt /etc/ssl/ca-bundle.pem /etc/ssl/cert.pem; do
    if [ -n "$candidate" ] && [ -r "$candidate" ]; then
      printf '%s' "$candidate"
      return 0
    fi
  done
  return 1
}

# Writes the CA bundle of the API: the CA file of the system and the CA of the mock AI service. .NET on Linux reads
# its root certificates from the file that SSL_CERT_FILE names, so the API trusts the service without a change to the
# trust store of the system. Prints the path of the bundle, or nothing when the environment has no mock AI CA.
write_api_ca_bundle() {
  local system_file bundle="$E2E_MOCK_AI_DIR/api-ca-bundle.pem"
  [ -s "$E2E_MOCK_AI_DIR/ca.crt" ] || return 0
  system_file="$(system_ca_file)" || die "No CA file of the system was found, so the API cannot trust the mock AI service and the public hosts at once. Set SSL_CERT_FILE to the CA file of the system."
  (
    umask 077
    {
      cat "$system_file"
      printf '\n'
      cat "$E2E_MOCK_AI_DIR/ca.crt"
    } > "$bundle.tmp"
  )
  mv "$bundle.tmp" "$bundle"
  printf '%s' "$bundle"
}

# --- ProPR API ---------------------------------------------------------------------------------------------------

api_output_dir() {
  printf '%s/bin/MeisterDev.ProPR.Api/debug' "$E2E_ARTIFACTS_DIR"
}

build_api() {
  local project="$E2E_CHECKOUT/src/MeisterDev.ProPR.Api/MeisterDev.ProPR.Api.csproj" build_tmp rc=0 lock_dir
  lock_dir="$(dirname "$E2E_BUILD_LOCK")"
  mkdir -p "$lock_dir" "$E2E_ARTIFACTS_DIR"
  build_tmp="$(mktemp -d -p "$E2E_TMP_DIR" build.XXXXXX)"
  log "Building the API from $E2E_CHECKOUT (waits for the shared build lock $E2E_BUILD_LOCK; log: $E2E_LOG_DIR/build.log)"
  TMPDIR="$build_tmp" MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    flock -o -w 1800 "$E2E_BUILD_LOCK" \
    dotnet build "$project" --artifacts-path "$E2E_ARTIFACTS_DIR" -c Debug --disable-build-servers -nologo -v minimal \
    > "$E2E_LOG_DIR/build.log" 2>&1 || rc=$?
  rm -rf "$build_tmp"
  if [ "$rc" -ne 0 ]; then
    tail -n 30 "$E2E_LOG_DIR/build.log" >&2
    die "The API build failed (exit $rc). See $E2E_LOG_DIR/build.log"
  fi
  stage_provider_add_ins
  log "API built into $(api_output_dir)"
}

# The project copies the AI provider add-ins from the default bin folders of their projects. With an artifacts path
# they are built elsewhere, so the environment copies them from the artifacts into the folder the host reads.
stage_provider_add_ins() {
  local target_root add_in_dir name
  target_root="$(api_output_dir)/provider-add-ins"
  mkdir -p "$target_root"
  for add_in_dir in "$E2E_ARTIFACTS_DIR"/bin/MeisterDev.Ai.Providers.*AddIn/debug; do
    [ -d "$add_in_dir" ] || continue
    name="$(basename "$(dirname "$add_in_dir")")"
    rm -rf "${target_root:?}/$name"
    cp -a "$add_in_dir" "$target_root/$name"
  done
}

# Prints the address at which the containers reach the host, as podman wrote it into the hosts file of the Forgejo
# container, and records it for a later start while the container is stopped.
container_host_address() {
  local address
  address="$(podman exec "$FORGEJO_CONTAINER" getent hosts host.containers.internal 2>/dev/null | awk 'NR == 1 { print $1 }' || true)"
  if [ -n "$address" ]; then
    env_set E2E_CONTAINER_HOST_ADDRESS "$address"
  else
    address="$(env_get E2E_CONTAINER_HOST_ADDRESS)"
  fi
  printf '%s' "$address"
}

# Prints the addresses for ASPNETCORE_URLS. The browser, the frontend dev server and the seed reach the API on
# 127.0.0.1. Forgejo delivers webhooks from its container to the address of host.containers.internal, which is not
# the loopback address. When that address belongs to an interface of the host, the API listens on 127.0.0.1 and on
# that address only. Otherwise podman forwards the connections to an address that the script cannot determine, and
# the API listens on every interface.
api_listen_urls() {
  local address host
  address="$(container_host_address)"
  if [ -z "$address" ]; then
    log "The address at which Forgejo reaches the host is unknown, so the API listens on 127.0.0.1 only and webhooks from Forgejo do not arrive"
    printf 'http://127.0.0.1:%s' "$E2E_API_PORT"
  elif [ "$address" = "127.0.0.1" ]; then
    printf 'http://127.0.0.1:%s' "$E2E_API_PORT"
  elif ip -o addr show 2>/dev/null | grep -qF " $address/"; then
    host="$address"
    case "$address" in *:*) host="[$address]" ;; esac
    printf 'http://127.0.0.1:%s;http://%s:%s' "$E2E_API_PORT" "$host" "$E2E_API_PORT"
  else
    log "Forgejo reaches the host at $address, which is no address of this host, so the API listens on every interface"
    printf 'http://0.0.0.0:%s' "$E2E_API_PORT"
  fi
}

start_api() {
  local output_dir api_home keys_dir listen_urls dotnet_root=() ca_bundle trust=()
  output_dir="$(api_output_dir)"
  [ -z "${DOTNET_ROOT:-}" ] || dotnet_root=(DOTNET_ROOT="$DOTNET_ROOT")
  [ -f "$output_dir/MeisterDev.ProPR.Api.dll" ] || die "No API build in $output_dir. Run 'up' to build it."
  if tracked_running api; then
    log "The API already runs (process group $(tracked_pid api))"
    return 0
  fi
  port_in_use "$E2E_API_PORT" && die "Port $E2E_API_PORT is in use by another process."

  api_home="$E2E_STATE_DIR/api-home"
  keys_dir="$E2E_STATE_DIR/data-protection-keys"
  mkdir -p "$api_home" "$keys_dir"
  # The key ring is stored unencrypted, so only the owner may list or read the directory, also when it already exists.
  chmod 700 "$keys_dir"
  env_set PROPR_ADMIN_USER "e2e-admin"
  env_secret PROPR_ADMIN_PASSWORD >/dev/null
  env_secret E2E_JWT_SECRET 32 >/dev/null
  listen_urls="$(api_listen_urls)"
  ca_bundle="$(write_api_ca_bundle)"
  [ -z "$ca_bundle" ] || trust=(SSL_CERT_FILE="$ca_bundle")

  log "Starting the API on $API_URL, listening on $listen_urls (log: $E2E_LOG_DIR/api.log)"
  # The process starts from an empty environment. HOME points into the state directory, so the Development host does
  # not load the user secrets of the owner, and no variable of the calling shell changes the configuration. Temporary
  # files go to the state directory, because /tmp can be a RAM-backed tmpfs.
  start_tracked api "$E2E_LOG_DIR/api.log" "$output_dir" \
    env -i \
    PATH="$PATH" \
    HOME="$api_home" \
    TMPDIR="$E2E_TMP_DIR" \
    LANG=C.UTF-8 \
    "${dotnet_root[@]}" \
    "${trust[@]}" \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    ASPNETCORE_ENVIRONMENT=Development \
    ASPNETCORE_URLS="$listen_urls" \
    DB_CONNECTION_STRING="$(env_get E2E_DB_CONNECTION_STRING)" \
    MEISTER_JWT_SECRET="$(env_get E2E_JWT_SECRET)" \
    MEISTER_BOOTSTRAP_ADMIN_USER="$(env_get PROPR_ADMIN_USER)" \
    MEISTER_BOOTSTRAP_ADMIN_PASSWORD="$(env_get PROPR_ADMIN_PASSWORD)" \
    MEISTER_DATA_PROTECTION_KEYS_PATH="$keys_dir" \
    MEISTER_ALLOW_PRIVATE_EGRESS=true \
    MEISTER_DEFAULT_ENABLED_PROVIDERS=azureDevOps,gitLab,github,forgejo \
    MEISTER_AUTH_RATELIMIT_PERMITS=1000 \
    MEISTER_AUTH_RATELIMIT_EXTENSION_PERMITS=1000 \
    CORS_ORIGINS="$UI_URL" \
    PROCURSOR_REMOTE_MODE=disabled \
    CHAT_ALLOWED_BY_DEFAULT=true \
    LOKI_URL= \
    OTLP_ENDPOINT= \
    dotnet "$output_dir/MeisterDev.ProPR.Api.dll"

  wait_for_http "The API" "$API_URL/livez" 180 api
  # The new process read a bundle with the current CA.
  rm -f -- "$E2E_MOCK_AI_API_RESTART_MARKER"
  log "The API answers on $API_URL"
}

# --- Frontend ----------------------------------------------------------------------------------------------------

# Prints the first packages of package-lock.json whose installed version differs from the locked one, from the record
# that npm keeps of the installed packages in node_modules/.package-lock.json. Optional packages are left out, because
# npm skips those that do not fit the platform. Prints nothing when the installation matches the lockfile.
frontend_dependency_drift() {
  local frontend="$1"
  jq -rn --slurpfile lock "$frontend/package-lock.json" --slurpfile installed "$frontend/node_modules/.package-lock.json" '
    ($installed[0].packages // {}) as $have
    | [($lock[0].packages // {}) | to_entries[]
       | select(.key != "" and (.value.optional | not) and (.value.link | not))
       | select(($have[.key].version // "") != (.value.version // ""))
       | .key | sub("^node_modules/"; "")]
    | .[0:5] | join(", ")'
}

# Installs the frontend dependencies when node_modules is missing or E2E_FORCE_NPM_CI=1. An installation that no longer
# matches package-lock.json, for example after a branch change, stops the start: the checkout may also serve a dev
# server of its own, which an npm ci from here would break.
install_frontend() {
  local frontend="$E2E_CHECKOUT/frontend" drift
  if [ -d "$frontend/node_modules" ] && [ "${E2E_FORCE_NPM_CI:-0}" != "1" ]; then
    if [ ! -f "$frontend/node_modules/.package-lock.json" ]; then
      log "No record of the installed packages in $frontend/node_modules, so the environment cannot compare them with package-lock.json"
      return 0
    fi
    drift="$(frontend_dependency_drift "$frontend")" || die "The installed frontend packages in $frontend could not be compared with package-lock.json."
    [ -z "$drift" ] && return 0
    die "The installed frontend packages in $frontend do not match package-lock.json ($drift). Run 'npm ci' there, or set E2E_FORCE_NPM_CI=1 to let the environment run it."
  fi
  log "Installing the frontend dependencies with npm ci in $frontend (log: $E2E_LOG_DIR/npm.log)"
  (cd "$frontend" && npm ci --no-audit --no-fund) > "$E2E_LOG_DIR/npm.log" 2>&1 \
    || die "npm ci failed. See $E2E_LOG_DIR/npm.log"
}

# The frontend configuration fixes the dev server port and the proxy target of /api. A configuration in the state
# directory imports it and replaces both, so the checkout stays unchanged.
write_vite_config() {
  local config_dir="$E2E_STATE_DIR/vite" base_config
  mkdir -p "$config_dir"
  base_config="$E2E_CHECKOUT/frontend/vite.config.ts"
  {
    printf 'import baseConfig from %s\n\n' "$(jq -Rn --arg v "$base_config" '$v')"
    printf 'const root = %s\n' "$(jq -Rn --arg v "$E2E_CHECKOUT/frontend" '$v')"
    printf 'const apiTarget = %s\n' "$(jq -Rn --arg v "$API_URL" '$v')"
    printf 'const port = %s\n\n' "$E2E_UI_PORT"
    cat <<'EOF'
// Generated by scripts/e2e/hub-env.sh: the configuration of the checkout with the port and the API target of the
// end-to-end environment.
export default async (env) => {
  const resolved = typeof baseConfig === 'function' ? await baseConfig(env) : baseConfig
  const server = resolved.server ?? {}
  const proxy = { ...(server.proxy ?? {}) }
  proxy['/api'] = { ...(proxy['/api'] ?? {}), target: apiTarget }
  return {
    ...resolved,
    root,
    server: { ...server, port, strictPort: true, proxy },
  }
}
EOF
  } > "$config_dir/vite.e2e.config.mjs"
}

start_frontend() {
  local frontend="$E2E_CHECKOUT/frontend"
  if tracked_running ui; then
    log "The frontend already runs (process group $(tracked_pid ui))"
    return 0
  fi
  port_in_use "$E2E_UI_PORT" && die "Port $E2E_UI_PORT is in use by another process."
  install_frontend
  write_vite_config
  log "Starting the frontend dev server on $UI_URL (log: $E2E_LOG_DIR/ui.log)"
  start_tracked ui "$E2E_LOG_DIR/ui.log" "$frontend" \
    env -i \
    PATH="$PATH" \
    HOME="$HOME" \
    TMPDIR="$E2E_TMP_DIR" \
    LANG=C.UTF-8 \
    VITE_API_BASE_URL=/api \
    node "$frontend/node_modules/vite/bin/vite.js" --config "$E2E_STATE_DIR/vite/vite.e2e.config.mjs"
  wait_for_http "The frontend" "$UI_URL/" 120 ui
  log "The frontend answers on $UI_URL"
}

# --- Removal and status ------------------------------------------------------------------------------------------

remove_containers() {
  local container volume
  for container in "$FORGEJO_CONTAINER" "$DB_CONTAINER" "$MOCK_AI_CONTAINER"; do
    if resource_exists container "$container"; then
      log "Removing container $container"
      podman rm -f -v "$container" >/dev/null
    fi
  done
  for volume in "$FORGEJO_VOLUME" "$DB_VOLUME"; do
    if resource_exists volume "$volume"; then
      log "Removing volume $volume"
      podman volume rm -f "$volume" >/dev/null
    fi
  done
}

remove_state() {
  local keep_build="$1" entry
  [ -d "$E2E_STATE_DIR" ] || return 0
  [ -f "$E2E_STATE_MARKER" ] || die "Refusing to delete $E2E_STATE_DIR: the state marker file is missing."
  if [ "$keep_build" = "1" ]; then
    log "Removing the state in $E2E_STATE_DIR apart from the build output"
    for entry in "$E2E_STATE_DIR"/* "$E2E_STATE_DIR"/.[!.]*; do
      [ -e "$entry" ] || continue
      case "$(basename "$entry")" in
        artifacts | .propr-hub-e2e-state) ;;
        *) rm -rf -- "$entry" ;;
      esac
    done
  else
    log "Removing the state directory $E2E_STATE_DIR"
    rm -rf -- "$E2E_STATE_DIR"
  fi
}

print_status() {
  local name pid url code mock_ai_url
  printf 'State directory: %s\n' "$E2E_STATE_DIR"
  printf 'Checkout:        %s\n' "$(env_get E2E_CHECKOUT)"
  printf 'Env file:        %s\n\n' "$E2E_ENV_FILE"
  printf 'Containers:\n'
  podman ps -a --filter "name=^$FORGEJO_CONTAINER\$" --filter "name=^$DB_CONTAINER\$" \
    --filter "name=^$MOCK_AI_CONTAINER\$" \
    --format '  {{.Names}}  {{.Status}}  {{.Ports}}  {{ index .Labels "'"$E2E_STATE_LABEL"'" }}'
  printf '\nProcesses:\n'
  for name in api ui; do
    pid="$(tracked_pid "$name" 2>/dev/null || true)"
    if tracked_running "$name"; then
      printf '  %-4s running, process group %s\n' "$name" "$pid"
    else
      printf '  %-4s stopped\n' "$name"
    fi
  done
  printf '\nEndpoints:\n'
  for url in "$FORGEJO_URL/api/v1/version" "$API_URL/livez" "$UI_URL/"; do
    code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 "$url" 2>/dev/null || true)"
    printf '  %-40s HTTP %s\n' "$url" "${code:-000}"
  done
  # Without the bearer token the mock AI service answers 401. A failed TLS check against the CA reads as 000.
  mock_ai_url="$(env_get MOCK_AI_URL)"
  if [ -n "$mock_ai_url" ] && [ -f "$E2E_MOCK_AI_DIR/ca.crt" ]; then
    code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 --cacert "$E2E_MOCK_AI_DIR/ca.crt" "$mock_ai_url/models" 2>/dev/null || true)"
    printf '  %-40s HTTP %s (401 without the token)\n' "$mock_ai_url/models" "${code:-000}"
  fi
}
