#!/usr/bin/env bash
set -euo pipefail

# Layered build & publish script for TinadecTerminal (`tinadec`) on Linux / macOS.
# Usage:
#   ./scripts/build-layered.sh --profile hand
#   ./scripts/build-layered.sh --profile full --publish --runtime linux-x64 --self-contained

PROFILE="full"
CONFIGURATION="Release"
RUNTIME=""
PUBLISH="false"
SELF_CONTAINED="false"
PUBLISH_AOT="false"
OUTPUT_DIR=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --profile|-p)
      PROFILE="$2"
      shift 2
      ;;
    --configuration|-c)
      CONFIGURATION="$2"
      shift 2
      ;;
    --runtime|-r)
      RUNTIME="$2"
      shift 2
      ;;
    --publish)
      PUBLISH="true"
      shift
      ;;
    --self-contained)
      SELF_CONTAINED="true"
      shift
      ;;
    --aot)
      PUBLISH_AOT="true"
      shift
      ;;
    --output|-o)
      OUTPUT_DIR="$2"
      shift 2
      ;;
    *)
      echo "Unknown argument: $1" >&2
      exit 2
      ;;
  esac
done

if [[ "$PROFILE" != "hand" && "$PROFILE" != "full" ]]; then
  echo "Invalid --profile '$PROFILE'. Must be 'hand' or 'full'." >&2
  exit 2
fi

unset Version || true
unset Ice_Version || true

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
PROJECT_PATH="$REPO_ROOT/src/TinadecTerminal/TinadecTerminal.csproj"

if [[ -z "$OUTPUT_DIR" ]]; then
  OUTPUT_DIR="$REPO_ROOT/artifacts/tinadec-$PROFILE"
fi

echo "[TinadecTerminal] Profile=$PROFILE Configuration=$CONFIGURATION Publish=$PUBLISH"

if [[ "$PUBLISH" == "true" ]]; then
  ARGS=(publish "$PROJECT_PATH" -c "$CONFIGURATION" "-p:TinadecProfile=$PROFILE" -o "$OUTPUT_DIR")
  if [[ -n "$RUNTIME" ]]; then
    ARGS+=(-r "$RUNTIME")
  fi
  if [[ "$SELF_CONTAINED" == "true" ]]; then
    ARGS+=(--self-contained true -p:PublishSingleFile=true)
  else
    ARGS+=(--self-contained false)
  fi
  if [[ "$PUBLISH_AOT" == "true" ]]; then
    ARGS+=(-p:PublishAot=true)
  fi
  dotnet "${ARGS[@]}"
  echo "[TinadecTerminal] Artifacts written to: $OUTPUT_DIR"
else
  dotnet build "$PROJECT_PATH" -c "$CONFIGURATION" "-p:TinadecProfile=$PROFILE"
fi

echo "[TinadecTerminal] Layered build ($PROFILE) succeeded."
