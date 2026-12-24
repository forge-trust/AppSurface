#!/usr/bin/env bash
# Bootstrap a clean agent checkout before .NET or Task is available. See CONTRIBUTING.md.
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

# Older environments can still request extra Yarn projects, including Yarn-only setup.
restore_yarn_projects() (
    [[ -n "${FE_RESTORE_PATTERNS:-}" ]] || exit 0
    IFS=';' read -ra patterns <<< "$FE_RESTORE_PATTERNS"
    shopt -s nullglob
    IFS=
    for pattern in "${patterns[@]}"; do
        # Expand the caller's globs without splitting paths containing spaces.
        for directory in $pattern; do
            if [[ -f "$directory/package.json" ]]; then
                (cd -- "$directory" && yarn install --immutable)
            fi
        done
    done
)

if [[ "${BE_RESTORE:-1}" == 0 ]]; then
    restore_yarn_projects
    exit 0
fi

profile=${APPSURFACE_PROFILE-full}
if [[ $# != 0 || ( "$profile" != core && "$profile" != full ) ]]; then
    echo 'Usage: APPSURFACE_PROFILE=core|full bash ./agent-setup.sh (default: full)' >&2
    exit 2
fi

# Node and Task publish SHA-256 sums alongside each release. Update the sums with the pins.
node_version=v24.18.0
task_version=3.55.0
case "$(uname -sm)" in
    'Linux x86_64')
        platform=linux arch=x64
        node_sha=783130984963db7ba9cbd01089eaf2c2efb055c7c1693c943174b967b3050cb8
        task_sha=82ed42072d958476ee5da1619366bcc6bff06cc567eb1403e83be3b03a21dd03 ;;
    'Linux aarch64')
        platform=linux arch=arm64
        node_sha=6b4484c2190274175df9aa8f28e2d758a819cb1c1fe6ab481e2f95b463ab8508
        task_sha=6dadcfe592c04b1ac4cbb3175cf4388a61e01359ce699164a2ddf441a50d36db ;;
    'Darwin x86_64')
        platform=darwin arch=x64
        node_sha=dfd0dbd3e721503434df7b7205e719f61b3a3a31b2bcf9729b8b91fea240f080
        task_sha=c52b69cddb55a495197a70926ec39c115fbeda60c018fafa50f14f931bab7088 ;;
    'Darwin arm64')
        platform=darwin arch=arm64
        node_sha=e1a97e14c99c803e96c7339403282ea05a499c32f8d83defe9ef5ec66f979ed1
        task_sha=d6629cdfda5a490e4290e8cba9641c12fe50c7a821689462fc76a1b83ade4c82 ;;
    *) echo 'AppSurface setup requires Linux or macOS on x64 or arm64.' >&2; exit 1 ;;
esac

# A sandbox can put a synthetic .git in /tmp. The Core tests need a temporary
# directory with no Git ancestor, even if the marker isn't a valid repository.
tools=$(python3 - "${APPSURFACE_HOME:-$HOME/.local/share/appsurface}" <<'PY'
from pathlib import Path
import sys

home = Path(sys.argv[1])
if not home.is_absolute() or ":" in str(home):
    sys.exit("Use an absolute APPSURFACE_HOME without a colon.")
temp = (home / "tmp").resolve()
for directory in (temp, *temp.parents):
    if (directory / ".git").exists():
        sys.exit(f"Found {directory}/.git. Set APPSURFACE_HOME outside Git worktrees.")
print(home)
PY
)
mkdir -p "$tools"
scratch=$(mktemp -d "$tools/.setup.XXXXXXXX")
trap 'rm -rf -- "$scratch"' EXIT

download() {
    curl --fail --silent --show-error --location --retry 3 --proto '=https' "$1" -o "$2"
}

# Verify before extraction. Publish a complete tool directory only after tar succeeds.
install_archive() {
    local url=$1 digest=$2 destination=$3 bits=256
    shift 3
    if [[ -e "$destination" || -L "$destination" ]]; then
        echo "Incomplete tool installation. Inspect $destination before retrying." >&2
        exit 1
    fi
    if [[ ${#digest} == 128 ]]; then bits=512; fi
    download "$url" "$scratch/archive.tar.gz"
    (
        cd "$scratch"
        if [[ "$platform" == darwin ]]; then
            echo "$digest  archive.tar.gz" | shasum -a "$bits" -c -
        else
            echo "$digest  archive.tar.gz" | "sha${bits}sum" -c -
        fi
        mkdir unpacked
        tar -xzf archive.tar.gz -C unpacked "$@"
        mv unpacked "$destination"
    )
}

install_sdk() {
    local feed=https://dotnetcli.blob.core.windows.net/dotnet
    local archive="dotnet-sdk-$sdk-${platform/darwin/osx}-$arch.tar.gz"
    local sdk_sha
    download "$feed/release-metadata/${sdk%.*}/releases.json" "$scratch/releases.json"
    sdk_sha=$(python3 - "$scratch/releases.json" "$sdk" "$archive" <<'PY'
import json, re, sys

metadata, version, archive = sys.argv[1:]
with open(metadata) as stream:
    releases = json.load(stream)["releases"]
for release in releases:
    for sdk in release.get("sdks", []):
        if sdk["version"] != version:
            continue
        for file in sdk["files"]:
            if file["url"].endswith("/" + archive) and re.fullmatch(r"[a-fA-F0-9]{128}", file["hash"]):
                print(file["hash"])
                sys.exit(0)
sys.exit("No Microsoft checksum for " + archive)
PY
)
    install_archive "$feed/Sdk/$sdk/$archive" "$sdk_sha" "$sdk_home"
}

check_version() {
    local tool=$1 expected=$2 actual=$3
    if [[ "$actual" != "$expected" ]]; then
        echo "Expected $tool $expected, found ${actual:-no version}." >&2
        exit 1
    fi
}

sdk=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"])')
if [[ ! "$sdk" =~ ^10\.0\.[0-9]+$ ]]; then
    echo 'Review global.json before upgrading the agent SDK.' >&2
    exit 1
fi

if [[ "$profile" == full ]]; then
    pnpm_spec=$(python3 -c 'import json; print(json.load(open("Web/package.json"))["packageManager"])')
    if [[ ! "$pnpm_spec" =~ ^pnpm@[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
        echo 'Expected an exact pnpm version in Web/package.json.' >&2
        exit 1
    fi
    node_home="$tools/node-$node_version"
    if [[ ! -x "$node_home/bin/node" ]]; then
        install_archive "https://nodejs.org/dist/$node_version/node-$node_version-$platform-$arch.tar.gz" \
            "$node_sha" "$node_home" --strip-components=1
    fi
fi

sdk_home="$tools/dotnet-$sdk"
if [[ ! -x "$sdk_home/dotnet" ]]; then
    install_sdk
fi

task_home="$tools/task-$task_version"
if [[ ! -x "$task_home/task" ]]; then
    release="https://github.com/go-task/task/releases/download/v$task_version"
    install_archive "$release/task_${platform}_${arch/x64/amd64}.tar.gz" "$task_sha" "$task_home" task
fi

tool_path="$sdk_home:$task_home:$HOME/.dotnet/tools"
if [[ "$profile" == full ]]; then
    tool_path="$node_home/bin:$tool_path"
fi
{
    printf 'export APPSURFACE_PROFILE=%q\n' "$profile"
    printf 'export APPSURFACE_HOME=%q\n' "$tools"
    printf 'export DOTNET_ROOT=%q\n' "$sdk_home"
    printf "export PATH=%q:\"\$PATH\"\n" "$tool_path"
    cat <<'ENV'
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DOTNET_PROCESSOR_COUNT="${DOTNET_PROCESSOR_COUNT:-4}"
export DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$APPSURFACE_HOME}"
export NUGET_PACKAGES="${NUGET_PACKAGES:-$APPSURFACE_HOME/packages}"
export XDG_DATA_HOME="${XDG_DATA_HOME:-$APPSURFACE_HOME/data}"
export XDG_CONFIG_HOME="${XDG_CONFIG_HOME:-$APPSURFACE_HOME/config}"
export XDG_CACHE_HOME="${XDG_CACHE_HOME:-$APPSURFACE_HOME/cache}"
export TMPDIR="$APPSURFACE_HOME/tmp"
mkdir -p "$TMPDIR"
ENV
} > "$scratch/env.sh"
# Use the same generated exports during setup and in subsequent shells.
# shellcheck source=/dev/null
source "$scratch/env.sh"

check_version .NET "$sdk" "$(dotnet --version)"
echo "AppSurface $profile, .NET $sdk"
task --version

if [[ "$profile" == full ]]; then
    check_version Node "$node_version" "$(node --version)"
    pnpm_version=${pnpm_spec#pnpm@}
    installed_pnpm=
    if [[ -x "$node_home/bin/pnpm" ]]; then
        installed_pnpm=$(pnpm --version) || installed_pnpm=
    fi
    if [[ "$installed_pnpm" != "$pnpm_version" ]]; then
        npm install --global --prefix "$node_home" --no-audit --no-fund --ignore-scripts "$pnpm_spec"
        installed_pnpm=$(pnpm --version)
    fi
    check_version pnpm "$pnpm_version" "$installed_pnpm"
    echo "Node $node_version, $pnpm_spec"
fi

dotnet tool restore
if [[ "$profile" == core ]]; then
    dotnet restore ForgeTrust.AppSurface.Core.Tests --locked-mode
    dotnet restore examples/config-key-contract --locked-mode
else
    bash .github/scripts/setup-pinned-aspire-bundle.sh
    dotnet restore ForgeTrust.AppSurface.slnx --locked-mode
    pnpm --dir Web install --frozen-lockfile
fi
restore_yarn_projects

dotnet run --project examples/config-key-contract --no-restore -c Release
dotnet test ForgeTrust.AppSurface.Core.Tests --no-restore -c Release
if [[ "$profile" == full ]]; then
    dotnet build examples/aspire-apphost --no-restore
    pnpm --dir Web run assets:typecheck
    pnpm --dir Web run assets:test
fi

mv "$scratch/env.sh" "$tools/env.sh"
printf 'Setup passed (%s). In each new Bash shell, run: source %q\n' "$profile" "$tools/env.sh"
