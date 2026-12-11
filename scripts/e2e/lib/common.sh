#!/usr/bin/env bash
# Settings and helpers shared by the commands of hub-env.sh. The file is sourced, not executed.

# Git hooks export GIT_DIR, GIT_INDEX_FILE and similar variables. A child git, dotnet or npm process that inherits
# them operates on the repository of the hook, so the environment drops every GIT_* variable before anything runs.
while IFS= read -r _e2e_git_variable; do
  unset "$_e2e_git_variable"
done < <(compgen -e | grep '^GIT_' || true)
unset _e2e_git_variable

# The containers and volumes have fixed names, so a second environment on the same machine needs another prefix,
# other ports and another state directory.
E2E_PREFIX="${E2E_PREFIX:-propr-hub-e2e}"

E2E_FORGEJO_PORT="${E2E_FORGEJO_PORT:-13000}"
E2E_DB_PORT="${E2E_DB_PORT:-55480}"
E2E_API_PORT="${E2E_API_PORT:-18080}"
E2E_UI_PORT="${E2E_UI_PORT:-15173}"
E2E_MOCK_AI_PORT="${E2E_MOCK_AI_PORT:-18443}"

E2E_FORGEJO_IMAGE="${E2E_FORGEJO_IMAGE:-codeberg.org/forgejo/forgejo:17.0.2-rootless}"
E2E_DB_IMAGE="${E2E_DB_IMAGE:-docker.io/pgvector/pgvector:pg17}"

# The mock AI service answers the review stages and the chat stage of ProPR without an AI provider. 'up' and 'restart'
# build its image from E2E_MOCK_AI_SOURCE when the image is missing or records another commit of the checkout in the
# label E2E_MOCK_AI_COMMIT_LABEL. The container reads the chat scripts of E2E_MOCK_AI_SCRIPTS_DIR, which it records in
# the label E2E_MOCK_AI_SCRIPTS_LABEL. E2E_MOCK_AI=0 leaves the service out.
E2E_MOCK_AI="${E2E_MOCK_AI:-1}"
E2E_MOCK_AI_IMAGE="${E2E_MOCK_AI_IMAGE:-localhost/propr-mock-ai:latest}"
E2E_MOCK_AI_COMMIT_LABEL="propr.mock-ai.commit"
E2E_MOCK_AI_SCRIPTS_DIR="$E2E_SCRIPT_DIR/mock-ai-scripts"
E2E_MOCK_AI_SCRIPTS_LABEL="propr.mock-ai.scripts-dir"

FORGEJO_CONTAINER="$E2E_PREFIX-forgejo"
DB_CONTAINER="$E2E_PREFIX-db"
MOCK_AI_CONTAINER="$E2E_PREFIX-mock-ai"
FORGEJO_VOLUME="$E2E_PREFIX-forgejo-data"
DB_VOLUME="$E2E_PREFIX-db-data"

FORGEJO_URL="http://localhost:$E2E_FORGEJO_PORT"
API_URL="http://localhost:$E2E_API_PORT"
UI_URL="http://localhost:$E2E_UI_PORT"
MOCK_AI_URL="https://localhost:$E2E_MOCK_AI_PORT/v1"

# A local ProPR instance started from this repository uses these ports and this container, so the environment never
# touches them.
E2E_RESERVED_PORTS=(8080 5173 5435)
E2E_RESERVED_CONTAINER="meisterpropr-pgvector-db"

# The services start in other working directories and read their paths from the state directory, so a relative
# E2E_STATE_DIR is resolved against the directory in which the script was started.
E2E_DEFAULT_STATE_DIR="$(realpath -m -s -- "$E2E_SCRIPT_REPO/.e2e/hub-env")"
E2E_STATE_DIR="${E2E_STATE_DIR:-$E2E_DEFAULT_STATE_DIR}"
case "$E2E_STATE_DIR" in
  /*) ;;
  *) E2E_STATE_DIR="$PWD/$E2E_STATE_DIR" ;;
esac
E2E_STATE_DIR="$(realpath -m -s -- "$E2E_STATE_DIR")"
E2E_STATE_MARKER="$E2E_STATE_DIR/.propr-hub-e2e-state"
# The containers and volumes carry the state directory that created them under this label.
E2E_STATE_LABEL="$E2E_PREFIX.state-dir"
E2E_ENV_FILE="$E2E_STATE_DIR/hub-env.env"
E2E_LOG_DIR="$E2E_STATE_DIR/logs"
E2E_PID_DIR="$E2E_STATE_DIR/pids"
E2E_TMP_DIR="$E2E_STATE_DIR/tmp"
E2E_ARTIFACTS_DIR="$E2E_STATE_DIR/artifacts"
# The CA and the server certificate of the mock AI service, and the CA bundle the API trusts.
E2E_MOCK_AI_DIR="$E2E_STATE_DIR/mock-ai"
# Exists from the creation of a new CA until the API has started again. An API that started before the CA was created
# does not trust it. The file outlasts a failed 'up', so the next 'up' still restarts that API.
E2E_MOCK_AI_API_RESTART_MARKER="$E2E_MOCK_AI_DIR/api-restart-needed"

# Builds of the environment queue behind one lock, so two builds never compete for memory. Point E2E_BUILD_LOCK at
# the lock of other builds on the machine to queue behind them as well.
E2E_BUILD_LOCK="${E2E_BUILD_LOCK:-${XDG_RUNTIME_DIR:-/tmp}/propr-hub-e2e-build.lock}"

log() {
  printf '%s [hub-env] %s\n' "$(date +%H:%M:%S)" "$*" >&2
}

die() {
  log "ERROR: $*"
  exit 1
}

require_tools() {
  local tool
  for tool in podman curl jq openssl setsid flock git dotnet node npm base64 ip ss; do
    command -v "$tool" >/dev/null 2>&1 || die "The tool '$tool' is required and was not found on PATH."
  done
}

check_settings() {
  local port reserved ports
  [[ "$E2E_PREFIX" =~ ^[a-zA-Z0-9][a-zA-Z0-9_.-]*$ ]] \
    || die "E2E_PREFIX '$E2E_PREFIX' is no valid container name: letters, digits, '_', '.' and '-', starting with a letter or digit."
  [ "$E2E_PREFIX-db" != "$E2E_RESERVED_CONTAINER" ] || die "E2E_PREFIX '$E2E_PREFIX' names the database container of the local ProPR instance."
  case "$E2E_MOCK_AI" in
    0 | 1) ;;
    *) die "E2E_MOCK_AI must be 0 or 1." ;;
  esac
  # The port of the mock AI service matters only while the environment starts the service.
  ports=("$E2E_FORGEJO_PORT" "$E2E_DB_PORT" "$E2E_API_PORT" "$E2E_UI_PORT")
  [ "$E2E_MOCK_AI" = "0" ] || ports+=("$E2E_MOCK_AI_PORT")
  for port in "${ports[@]}"; do
    for reserved in "${E2E_RESERVED_PORTS[@]}"; do
      [ "$port" != "$reserved" ] || die "Port $port belongs to the local ProPR instance and cannot be used."
    done
  done
}

# Prints whether something listens on a local TCP port.
# A failure of ss stops the script, because an unknown answer would report every port as free.
port_in_use() {
  local port="$1" listening
  listening="$(ss -Hltn "sport = :$port")" || die "ss could not list the listening sockets, so the script cannot tell whether port $port is free."
  [ -n "$listening" ]
}

# The state directory holds passwords and access tokens. Inside a Git checkout, Git has to ignore it, so that 'git add'
# cannot stage the env file. The check runs from the nearest existing directory, because the state directory may not
# exist yet.
require_ignored_state_dir() {
  local existing="$E2E_STATE_DIR" toplevel
  while [ ! -d "$existing" ]; do existing="$(dirname -- "$existing")"; done
  toplevel="$(git -C "$existing" rev-parse --show-toplevel 2>/dev/null)" || return 0
  git -C "$toplevel" check-ignore -q -- "$E2E_STATE_DIR/" \
    || die "The state directory $E2E_STATE_DIR is inside the Git checkout $toplevel, which does not ignore it. Add it to .gitignore or choose a directory outside the checkout."
}

ensure_state_dir() {
  require_ignored_state_dir
  mkdir -p "$E2E_STATE_DIR" "$E2E_LOG_DIR" "$E2E_PID_DIR" "$E2E_TMP_DIR"
  [ -f "$E2E_STATE_MARKER" ] || printf 'State directory of the ProPR hub end-to-end environment.\n' > "$E2E_STATE_MARKER"
  [ -f "$E2E_ENV_FILE" ] || : > "$E2E_ENV_FILE"
  chmod 600 "$E2E_ENV_FILE"
}

random_secret() {
  openssl rand -hex "${1:-24}"
}

# Reads one key of the env file; prints nothing when the key is absent.
env_get() {
  local key="$1"
  [ -f "$E2E_ENV_FILE" ] || return 0
  sed -n "s/^${key}=//p" "$E2E_ENV_FILE" | tail -n 1
}

# Copies the env file without the lines of one key to the given file. grep exits with 1 when no line remains, which is
# an empty copy. Any other status is an error: the copy is removed, the env file stays as it is, and the script stops.
env_copy_without_key() {
  local key="$1" target="$2" rc=0
  grep -v "^${key}=" "$E2E_ENV_FILE" > "$target" || rc=$?
  if [ "$rc" -gt 1 ]; then
    rm -f "$target"
    die "Copying $E2E_ENV_FILE without the key $key failed (grep exited with $rc). The env file was not changed."
  fi
}

# Writes one key of the env file, replacing an earlier value. Values must not contain newlines.
env_set() {
  local key="$1" value="$2" tmp
  tmp="$(mktemp -p "$E2E_TMP_DIR")"
  if [ -f "$E2E_ENV_FILE" ]; then
    env_copy_without_key "$key" "$tmp"
  fi
  printf '%s=%s\n' "$key" "$value" >> "$tmp"
  mv "$tmp" "$E2E_ENV_FILE"
  chmod 600 "$E2E_ENV_FILE"
}

# Removes one key from the env file. A missing key or a missing file changes nothing.
env_unset() {
  local key="$1" tmp
  [ -f "$E2E_ENV_FILE" ] || return 0
  tmp="$(mktemp -p "$E2E_TMP_DIR")"
  env_copy_without_key "$key" "$tmp"
  mv "$tmp" "$E2E_ENV_FILE"
  chmod 600 "$E2E_ENV_FILE"
}

# Returns the stored value of a key, generating and storing a random one on first use.
env_secret() {
  local key="$1" value
  value="$(env_get "$key")"
  if [ -z "$value" ]; then
    value="$(random_secret "${2:-24}")"
    env_set "$key" "$value"
  fi
  printf '%s' "$value"
}

# Resolves the checkout the API and the frontend run from: an explicit argument, then the checkout recorded at the
# last start, then the repository this script lives in.
resolve_checkout() {
  local requested="${1:-}" recorded
  if [ -n "$requested" ]; then
    E2E_CHECKOUT="$(cd "$requested" && pwd)" || die "The checkout '$requested' does not exist."
  else
    recorded="$(env_get E2E_CHECKOUT)"
    if [ -n "$recorded" ] && [ -d "$recorded" ]; then
      E2E_CHECKOUT="$recorded"
    else
      E2E_CHECKOUT="$E2E_SCRIPT_REPO"
    fi
  fi
  [ -f "$E2E_CHECKOUT/src/MeisterDev.ProPR.Api/MeisterDev.ProPR.Api.csproj" ] \
    || die "The checkout '$E2E_CHECKOUT' has no src/MeisterDev.ProPR.Api project."
  [ -f "$E2E_CHECKOUT/frontend/package.json" ] || die "The checkout '$E2E_CHECKOUT' has no frontend/package.json."
}

# --- Processes ---------------------------------------------------------------------------------------------------

# Starts a command in its own session, so it outlives this script and can be stopped as one process group. Job control
# stays off: a background job of a non-interactive shell is no group leader, so setsid execs the command in place and
# $! is the process group of the service. The pid file holds the process group and the start time of its leader.
start_tracked() {
  local name="$1" log_file="$2" workdir="$3" pid
  shift 3
  (
    cd "$workdir" || exit 1
    exec setsid "$@" < /dev/null >> "$log_file" 2>&1
  ) &
  pid="$!"
  printf '%s %s\n' "$pid" "$(process_start_time "$pid" || true)" > "$E2E_PID_DIR/$name.pid"
}

# Prints the start time of a process in clock ticks after boot, field 22 of /proc/PID/stat. The name in field 2 can
# contain spaces and parentheses, so the fields are counted after its closing parenthesis.
process_start_time() {
  local stat fields
  stat="$(cat "/proc/$1/stat" 2>/dev/null)" || return 1
  read -r -a fields <<< "${stat##*) }"
  [ -n "${fields[19]:-}" ] || return 1
  printf '%s' "${fields[19]}"
}

# Succeeds when a file was last written after the machine booted.
written_since_boot() {
  local boot written
  boot="$(awk '$1 == "btime" { print $2 }' /proc/stat 2>/dev/null)"
  written="$(stat -c %Y "$1" 2>/dev/null)"
  [ -n "$boot" ] && [ -n "$written" ] && [ "$written" -ge "$boot" ]
}

tracked_pid() {
  local file="$E2E_PID_DIR/$1.pid" pid=""
  [ -f "$file" ] || return 1
  read -r pid _ < "$file" || true
  printf '%s' "$pid"
}

# Succeeds when the process group of a service runs and is the one the environment started. The system reuses the id
# of a process group after its processes have ended, for example after a restart of the machine, and the leader of a
# group that reuses the id has another start time. When the leader has ended while other processes of the group run,
# or when the pid file holds no start time, the group counts as the service only if the pid file was written since
# the last boot.
tracked_running() {
  local file="$E2E_PID_DIR/$1.pid" pid="" started="" current
  [ -f "$file" ] || return 1
  read -r pid started < "$file" || true
  [ -n "$pid" ] && kill -0 -- "-$pid" 2>/dev/null || return 1
  if [ -n "$started" ] && current="$(process_start_time "$pid")"; then
    [ "$current" = "$started" ]
    return
  fi
  written_since_boot "$file"
}

stop_tracked() {
  local name="$1" pid attempt
  pid="$(tracked_pid "$name")" || return 0
  if tracked_running "$name"; then
    log "Stopping $name (process group $pid)"
    kill -TERM -- "-$pid" 2>/dev/null || true
    for ((attempt = 0; attempt < 100; attempt++)); do
      kill -0 -- "-$pid" 2>/dev/null || break
      sleep 0.1
    done
    kill -KILL -- "-$pid" 2>/dev/null || true
  elif [ -n "$pid" ] && kill -0 -- "-$pid" 2>/dev/null; then
    log "Leaving process group $pid alone: it was not started by this environment"
  fi
  rm -f "$E2E_PID_DIR/$name.pid"
}

# Waits until a URL answers with any HTTP status below 500. Stops early when the tracked process has exited.
wait_for_http() {
  local name="$1" url="$2" timeout="$3" tracked="${4:-}" waited=0 code
  while [ "$waited" -lt "$timeout" ]; do
    code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 "$url" 2>/dev/null || true)"
    if [ -n "$code" ] && [ "$code" != "000" ] && [ "$code" -lt 500 ]; then
      return 0
    fi
    if [ -n "$tracked" ] && ! tracked_running "$tracked"; then
      die "$name exited before it became ready. See $E2E_LOG_DIR/$tracked.log"
    fi
    sleep 1
    waited=$((waited + 1))
  done
  die "$name did not answer at $url within ${timeout}s."
}

# --- HTTP --------------------------------------------------------------------------------------------------------

# Quotes a value for a curl configuration file. Inside double quotes curl reads \\, \", \t, \n and \r as escapes.
curl_config_quote() {
  local value="$1"
  value="${value//\\/\\\\}"
  value="${value//\"/\\\"}"
  value="${value//$'\t'/\\t}"
  value="${value//$'\n'/\\n}"
  value="${value//$'\r'/\\r}"
  printf '"%s"' "$value"
}

# Sends one request and leaves the status in HTTP_STATUS and the body in HTTP_BODY. Call it directly, not in a command
# substitution, so the two variables reach the caller. The options after the URL are -H HEADER, --data BODY and
# -u USER:PASSWORD. They carry tokens and passwords, so curl reads them from a configuration file that only the owner
# can read, and not from its command line, which other local users can see in the process list.
http_request() {
  local method="$1" url="$2" out config
  shift 2
  out="$(mktemp -p "$E2E_TMP_DIR")"
  config="$(mktemp -p "$E2E_TMP_DIR")"
  {
    printf 'url = %s\n' "$(curl_config_quote "$url")"
    printf 'request = %s\n' "$(curl_config_quote "$method")"
    while [ "$#" -gt 0 ]; do
      if [ "$#" -lt 2 ]; then
        rm -f "$out" "$config"
        die "http_request: the option '$1' needs a value."
      fi
      case "$1" in
        -H) printf 'header = %s\n' "$(curl_config_quote "$2")" ;;
        --data) printf 'data-raw = %s\n' "$(curl_config_quote "$2")" ;;
        -u) printf 'user = %s\n' "$(curl_config_quote "$2")" ;;
        *)
          rm -f "$out" "$config"
          die "http_request: the option '$1' is not supported."
          ;;
      esac
      shift 2
    done
  } > "$config"
  HTTP_STATUS="$(curl -sS -o "$out" -w '%{http_code}' --max-time 60 -K "$config" 2>/dev/null)" || HTTP_STATUS="000"
  HTTP_BODY="$(cat "$out")"
  rm -f "$out" "$config"
}

# Fails with the response body unless HTTP_STATUS is one of the given codes.
expect_status() {
  local context="$1" code
  shift
  for code in "$@"; do
    [ "$HTTP_STATUS" = "$code" ] && return 0
  done
  die "$context answered HTTP $HTTP_STATUS (expected $*): ${HTTP_BODY:0:600}"
}

# --- Git ---------------------------------------------------------------------------------------------------------

# Runs git with an empty environment apart from PATH and a home directory of the environment, so neither variables
# of a calling hook nor the global configuration of the user (signing, hooks, credential helpers) apply.
clean_git() {
  local git_home="$E2E_STATE_DIR/git-home"
  mkdir -p "$git_home"
  env -i PATH="$PATH" HOME="$git_home" TMPDIR="$E2E_TMP_DIR" LANG=C.UTF-8 GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0 \
    git -c init.defaultBranch=main -c commit.gpgsign=false -c tag.gpgsign=false -c core.hooksPath=/dev/null \
    -c advice.detachedHead=false "$@"
}
