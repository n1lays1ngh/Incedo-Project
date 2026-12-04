#!/usr/bin/env bash
# Stores the AI assistant's keys. Values are typed with hidden input and never printed or written to git.
#
#   ./scripts/ai-keys.sh local    # dotnet user-secrets for the local API
#   ./scripts/ai-keys.sh cloud    # SSM Parameter Store (SecureString) for the deployed Lambda, then restarts it
#
# DECISION_PROVIDER picks who answers sentiment / category / next-best actions:
#   cloudflare  Jev on Cloudflare Workers AI (asks for Account ID + API token)
#   jev         Jev on Vercel AI Gateway     (asks for the AI Gateway key)
#   aicredits   Jev via AICredits (aicredits.in, billed in INR; asks for the AICredits key)
#   gemini      Gemini fallback               (no extra key)
# The summary and draft reply always use Gemini. Press Enter at any prompt to keep the existing value.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="$HOME/.dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 AWS_PAGER=""
TARGET="${1:-}"
PROVIDER="${DECISION_PROVIDER:-cloudflare}"
case "$PROVIDER" in cloudflare|jev|aicredits|gemini) ;; *) echo "DECISION_PROVIDER must be cloudflare, jev, aicredits or gemini"; exit 1;; esac
case "$TARGET" in local|cloud) ;; *) echo "Usage: $0 local|cloud"; exit 1;; esac

# Prompt and line break go to stderr: only the value itself may reach stdout, which the caller captures.
ask() {
  local value
  read -r -s -p "$1 (Enter to keep current): " value
  echo >&2
  value="${value//[[:space:]]/}"  # keys and ids never contain whitespace; drop pasted spaces or line breaks
  printf '%s' "$value"
}

# setting-name|value pairs to store; empty values are skipped (keeps what is there).
declare -a SETTINGS=()
SETTINGS+=("Gemini:ApiKey|$(ask 'Gemini API key (Google AI Studio)')")
case "$PROVIDER" in
  cloudflare)
    SETTINGS+=("Cloudflare:AccountId|$(ask 'Cloudflare Account ID')")
    SETTINGS+=("Cloudflare:ApiToken|$(ask 'Cloudflare Workers AI API token')")
    ;;
  jev)
    SETTINGS+=("Jev:ApiKey|$(ask 'Vercel AI Gateway API key')")
    SETTINGS+=("Jev:BaseUrl|https://ai-gateway.vercel.sh/v1")
    SETTINGS+=("Jev:Model|typesafe-ai/jev")
    SETTINGS+=("Jev:Format|gateway")
    ;;
  aicredits)
    # Same Jev client and /v1/decisions endpoint, but AICredits expects TypeSafe's native request format.
    SETTINGS+=("Jev:ApiKey|$(ask 'AICredits API key (sk-...)')")
    SETTINGS+=("Jev:BaseUrl|https://api.aicredits.in/v1")
    SETTINGS+=("Jev:Model|typesafe/jev-1.14")
    SETTINGS+=("Jev:Format|native")
    ;;
esac
# aicredits uses the Jev client; the stored provider name is what the API understands.
SETTINGS+=("Ai:DecisionProvider|$([ "$PROVIDER" = aicredits ] && echo jev || echo "$PROVIDER")")

if [ "$TARGET" = cloud ]; then
  REGION="${REGION:-ap-southeast-1}"
  export AWS_REGION="$REGION" AWS_DEFAULT_REGION="$REGION"
  for pair in "${SETTINGS[@]}"; do
    name="${pair%%|*}"; value="${pair#*|}"
    [ -n "$value" ] || continue
    type=SecureString; case "$name" in Ai:DecisionProvider|Jev:BaseUrl|Jev:Model|Jev:Format) type=String;; esac
    aws ssm put-parameter --name "/bank-portal/${name//://}" --type "$type" --value "$value" --overwrite >/dev/null
  done
  # A new CONFIG_STAMP starts fresh Lambda instances, which reload settings from SSM.
  aws lambda update-function-configuration --function-name bank-api \
    --environment "Variables={Ssm__Path=/bank-portal/,CONFIG_STAMP=$(date +%s)}" >/dev/null
  aws lambda wait function-updated-v2 --function-name bank-api
  echo "Saved to SSM (decision provider: $PROVIDER) and restarted the Lambda."
else
  cd "$ROOT/api"
  for pair in "${SETTINGS[@]}"; do
    name="${pair%%|*}"; value="${pair#*|}"
    [ -n "$value" ] || continue
    dotnet user-secrets set "$name" "$value" --project Bank.Api >/dev/null
  done
  echo "Saved to user-secrets (decision provider: $PROVIDER). Restart the API to use them."
fi
