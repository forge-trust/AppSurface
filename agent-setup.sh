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

# Node and Task publish SHA-256 sums alongside each release. Update the sums with the pins.
node_version=v24.18.0
task_version=3.53.1
case "$(uname -sm)" in
    'Linux x86_64')
        platform=linux arch=x64
        node_sha=783130984963db7ba9cbd01089eaf2c2efb055c7c1693c943174b967b3050cb8
        task_sha=a54a408f6861ff921f6e87774180db31bacd8c1e7c944ca696db9fea49a82fc7 ;;
    'Linux aarch64')
        platform=linux arch=arm64
        node_sha=6b4484c2190274175df9aa8f28e2d758a819cb1c1fe6ab481e2f95b463ab8508
        task_sha=e3ad19101493a0112e1f22ae8ccc54bf03e533b1076a0ca1e6c782a09ad2e588 ;;
    'Darwin x86_64')
        platform=darwin arch=x64
        node_sha=dfd0dbd3e721503434df7b7205e719f61b3a3a31b2bcf9729b8b91fea240f080
        task_sha=7f1a702d54a789cb818a636039a83df071f4179893133afafa4eba351a7e19ef ;;
    'Darwin arm64')
        platform=darwin arch=arm64
        node_sha=e1a97e14c99c803e96c7339403282ea05a499c32f8d83defe9ef5ec66f979ed1
        task_sha=85d2d96c2380b33d7855b07b3f7a20dc7ca0eda999a26efa0fb5f6f32b366cd7 ;;
    *) echo 'AppSurface setup requires Linux or macOS on x64 or arm64.' >&2; exit 1 ;;
esac

tools="$HOME/.local/share/appsurface"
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
    sdk_sha=$("$node" -e '
        const [file, version, archive] = process.argv.slice(1);
        const sdk = require(file).releases.flatMap(r => r.sdks).find(s => s?.version === version);
        const hash = sdk?.files.find(f => f.url.endsWith("/" + archive))?.hash;
        if (!/^[a-f0-9]{128}$/i.test(hash)) throw Error("No Microsoft checksum for " + archive);
        console.log(hash);
    ' "$scratch/releases.json" "$sdk" "$archive")
    install_archive "$feed/Sdk/$sdk/$archive" "$sdk_sha" "$sdk_home"
}

check_version() {
    local tool=$1 expected=$2 actual=$3
    if [[ "$actual" != "$expected" ]]; then
        echo "Expected $tool $expected, found ${actual:-no version}." >&2
        exit 1
    fi
}

node_home="$tools/node-$node_version"
if [[ ! -x "$node_home/bin/node" ]]; then
    install_archive "https://nodejs.org/dist/$node_version/node-$node_version-$platform-$arch.tar.gz" \
        "$node_sha" "$node_home" --strip-components=1
fi
node="$node_home/bin/node"
sdk=$("$node" -p 'require("./global.json").sdk.version')
pnpm_spec=$("$node" -p 'require("./Web/package.json").packageManager')
if [[ ! "$sdk" =~ ^10\.0\.[0-9]+$ || ! "$pnpm_spec" =~ ^pnpm@[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo 'Review global.json and Web/package.json before upgrading the agent toolchain.' >&2
    exit 1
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

{
    printf 'export DOTNET_ROOT=%q\n' "$sdk_home"
    printf "export PATH=%q:\"\$PATH\"\n" "$sdk_home:$node_home/bin:$task_home:$HOME/.dotnet/tools"
    echo 'export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1'
} > "$scratch/env.sh"
# Use the same generated exports during setup and in subsequent shells.
# shellcheck source=/dev/null
source "$scratch/env.sh"

# Keep pnpm outside the checkout and the system Node installation.
pnpm_version=${pnpm_spec#pnpm@}
installed_pnpm=
if [[ -x "$node_home/bin/pnpm" ]]; then
    installed_pnpm=$(pnpm --version) || installed_pnpm=
fi
if [[ "$installed_pnpm" != "$pnpm_version" ]]; then
    npm install --global --prefix "$node_home" --no-audit --no-fund --ignore-scripts "$pnpm_spec"
    installed_pnpm=$(pnpm --version)
fi
check_version .NET "$sdk" "$(dotnet --version)"
check_version Node "$node_version" "$(node --version)"
check_version pnpm "$pnpm_version" "$installed_pnpm"
echo ".NET $sdk, Node $node_version, $pnpm_spec"
task --version

dotnet tool restore
bash .github/scripts/setup-pinned-aspire-bundle.sh
dotnet restore ForgeTrust.AppSurface.slnx --locked-mode
pnpm --dir Web install --frozen-lockfile
restore_yarn_projects

dotnet test ForgeTrust.AppSurface.Core.Tests --no-restore
dotnet build examples/aspire-apphost --no-restore
pnpm --dir Web run assets:typecheck
pnpm --dir Web run assets:test

mv "$scratch/env.sh" "$tools/env.sh"
echo "Setup passed. In each new Bash shell, run: source \"\$HOME/.local/share/appsurface/env.sh\""
