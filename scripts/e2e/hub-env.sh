#!/usr/bin/env bash
# Local end-to-end environment for ProPR feature work: Forgejo, a dedicated PostgreSQL, a mock AI service, the ProPR
# API and the frontend dev server, built from a checkout of your choice, and seeded with an organization,
# repositories, pull requests, accounts, tokens and an AI connection, so a review job runs without an AI provider.
#
# Usage: scripts/e2e/hub-env.sh <command> [options]
#
# Commands:
#   up          Starts Forgejo, PostgreSQL and the mock AI service, builds and starts the API, starts the frontend dev
#               server.
#   seed        Seeds Forgejo and ProPR and writes the env file. Safe to run again.
#   down        Stops the processes, removes the containers and volumes, and deletes the state directory.
#   status      Shows the containers, processes and endpoints.
#   env         Prints the env file.
#   restart     Rebuilds and restarts the API, and restarts the frontend dev server, without touching the data. It also
#               starts the mock AI service and builds its image again when the mock checkout changed.
#
# Options:
#   --checkout PATH   Checkout to build and serve (up, restart). Default: the checkout recorded at the last 'up',
#                     else the repository this script lives in.
#   --keep-build      With 'down': keeps the build output, so the next 'up' builds incrementally.
#   --skip-build      With 'up' or 'restart': starts the existing build of the API and the existing image of the mock AI
#                     service without building them.
#
# Ports: Forgejo 13000, PostgreSQL 55480, API 18080, frontend 15173, mock AI service 18443. E2E_FORGEJO_PORT,
#        E2E_DB_PORT, E2E_API_PORT, E2E_UI_PORT and E2E_MOCK_AI_PORT change them.
# State: .e2e/hub-env/ in the repository of this script, or E2E_STATE_DIR. The env file is hub-env.env in it. The
#        containers and volumes record the state directory that created them, and a command with another state
#        directory refuses to use or remove them. The env file holds passwords and tokens, so a state directory inside
#        a Git checkout has to be ignored by Git.
# Mock AI service: the OpenAI-compatible service of the repository propr-mock-ai answers every review stage with no
#        findings, and it answers the chat stage with a fixed text or with the script that a user message selects with
#        [mock-script:<name>]. It serves HTTPS on MOCK_AI_URL with a certificate of a local CA in mock-ai/ of the state
#        directory, and it requires the bearer token MOCK_AI_BEARER_TOKEN of the env file. The API trusts the CA through
#        SSL_CERT_FILE, which names a bundle of the CA file of the system and that CA. 'up' and 'restart' build the
#        image localhost/propr-mock-ai:latest from E2E_MOCK_AI_SOURCE, by default the directory propr-mock-ai next to
#        the main checkout of this repository, when the image is missing or was built from another commit of that
#        checkout, which the image records in the label propr.mock-ai.commit. While the checkout has uncommitted
#        changes, every 'up' and 'restart' builds the image again and says so in its output. A new image replaces the
#        container. The container mounts scripts/e2e/mock-ai-scripts of this checkout read-only at MOCK_AI_SCRIPTS_DIR,
#        so the service reads the chat scripts of the tests from there, and a script there replaces a built-in script
#        of the same name. The service reads a script on every request, so a new or changed script needs no restart.
#        'seed' creates the AI connection "Mock AI (e2e)" of the client Acme to the service and binds the model
#        local-review-chat to the purpose Review default. The API runs with CHAT_ALLOWED_BY_DEFAULT=true,
#        and 'seed' replaces the chat settings of Acme: local-review-chat is the single chat model and the default, and the
#        chat scope covers every SCM scope and every ProCursor source. A later 'seed' restores the model and the binding
#        when they were changed in the console, writes the chat settings again, and sets the bearer token of the env
#        file on the connection again. 'seed' fails when a purpose mapping or another active AI connection of the client sends Review default,
#        Triage or an effort tier to another model. 'up' and 'restart' create the mock AI container again when it holds
#        another token than the env file, and 'up' creates the Forgejo container again when its webhook allow list lacks
#        the current host address.
# Variables: E2E_MOCK_AI=0 starts the environment without the mock AI service, and 'seed' then creates no AI
#        connection. E2E_MOCK_AI_SOURCE is the checkout of propr-mock-ai to build from, E2E_MOCK_AI_IMAGE the image.
#        E2E_PREFIX names the containers and volumes (default propr-hub-e2e); a second environment on the same machine
#        needs another prefix, other ports and another state directory. E2E_BUILD_LOCK is the lock file that the API
#        build and the image build wait for. E2E_PROPR_LICENSE_FILE activates a license during 'seed', so a review
#        target can be created.
set -euo pipefail
set +m

E2E_SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
E2E_SCRIPT_REPO="$(cd "$E2E_SCRIPT_DIR/../.." && pwd)"

# shellcheck source=lib/common.sh
. "$E2E_SCRIPT_DIR/lib/common.sh"
# shellcheck source=lib/services.sh
. "$E2E_SCRIPT_DIR/lib/services.sh"
# shellcheck source=lib/seed-forgejo.sh
. "$E2E_SCRIPT_DIR/lib/seed-forgejo.sh"
# shellcheck source=lib/seed-propr.sh
. "$E2E_SCRIPT_DIR/lib/seed-propr.sh"

usage() {
  sed -n '2,/^set -euo/p' "${BASH_SOURCE[0]}" | sed -e '$d' -e 's/^# \{0,1\}//'
}

command="${1:-}"
[ -n "$command" ] || { usage; exit 1; }
shift

checkout_arg=""
recorded_checkout=""
keep_build=0
skip_build=0
while [ "$#" -gt 0 ]; do
  case "$1" in
    --checkout)
      [ "$#" -ge 2 ] || die "--checkout needs a path."
      checkout_arg="$2"
      shift
      ;;
    --checkout=*) checkout_arg="${1#--checkout=}" ;;
    --keep-build) keep_build=1 ;;
    --skip-build) skip_build=1 ;;
    -h | --help) usage; exit 0 ;;
    *) die "Unknown option '$1'." ;;
  esac
  shift
done

check_settings

case "$command" in
  up)
    require_tools
    require_owned_resources
    ensure_state_dir
    resolve_checkout "$checkout_arg"
    # 'up' keeps a running API and frontend, so it cannot switch them to another checkout.
    recorded_checkout="$(env_get E2E_CHECKOUT)"
    if [ -n "$recorded_checkout" ] && [ "$recorded_checkout" != "$E2E_CHECKOUT" ] \
      && { tracked_running api || tracked_running ui; }; then
      die "The API or the frontend runs from $recorded_checkout. Run '$0 restart --checkout $E2E_CHECKOUT' to switch to $E2E_CHECKOUT."
    fi
    env_set E2E_CHECKOUT "$E2E_CHECKOUT"
    env_set E2E_STATE_DIR "$E2E_STATE_DIR"
    log "Checkout: $E2E_CHECKOUT"
    start_forgejo
    start_database
    # The API trusts the CA of the mock AI service from its start on, so the service and its CA come first.
    if [ "$E2E_MOCK_AI" = "1" ]; then
      start_mock_ai "$skip_build"
      # The API reads its CA bundle at start, so a running API does not trust a CA created after it. The API stops
      # here and starts again below with a bundle that holds the new CA. The marker file also covers a CA that an
      # earlier 'up' created before it failed.
      if [ -f "$E2E_MOCK_AI_API_RESTART_MARKER" ] && tracked_running api; then
        log "The running API does not trust the new CA of the mock AI service; restarting the API"
        stop_tracked api
      fi
    fi
    # A build overwrites the assemblies the running API has loaded, so 'up' builds only while the API is stopped.
    if tracked_running api; then
      log "The API already runs; 'restart' rebuilds and restarts it"
    elif [ "$skip_build" = "0" ]; then
      build_api
    fi
    start_api
    start_frontend
    log "Up. Run '$0 seed' next. Env file: $E2E_ENV_FILE"
    ;;
  seed)
    require_tools
    require_owned_resources
    ensure_state_dir
    seed_forgejo
    seed_propr
    log "Seeded. Env file: $E2E_ENV_FILE"
    ;;
  restart)
    require_tools
    require_owned_resources
    ensure_state_dir
    resolve_checkout "$checkout_arg"
    env_set E2E_CHECKOUT "$E2E_CHECKOUT"
    stop_tracked ui
    stop_tracked api
    # The API is stopped here, so it trusts a CA that the mock AI service creates now from its start on.
    if [ "$E2E_MOCK_AI" = "1" ]; then
      start_mock_ai "$skip_build"
    fi
    if [ "$skip_build" = "0" ]; then
      build_api
    fi
    start_api
    start_frontend
    ;;
  down)
    # Without podman the containers and volumes stay, so the state directory with their passwords stays as well.
    command -v podman >/dev/null 2>&1 || die "The tool 'podman' is required to remove the containers and volumes."
    require_owned_resources
    stop_tracked ui
    stop_tracked api
    remove_containers
    remove_state "$keep_build"
    log "Down."
    ;;
  status)
    print_status
    ;;
  env)
    [ -f "$E2E_ENV_FILE" ] || die "No env file at $E2E_ENV_FILE. Run 'up' and 'seed' first."
    cat "$E2E_ENV_FILE"
    ;;
  -h | --help | help)
    usage
    ;;
  *)
    usage
    exit 1
    ;;
esac
