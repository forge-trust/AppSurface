"""Run the #888 package-only smoke in private restore and runtime directories.

protects=exact coordinated packages and the worker installed by the real SDK targets
fails_when=restore escapes, a dependency leaks, or the installed payload differs or cannot run
no_claim=release authorization, real Keycloak, supervised lifecycle, or browser acceptance
"""

from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import platform
import re
import subprocess
import sys
import tempfile
from xml.etree import ElementTree
from xml.sax.saxutils import quoteattr

from package_worker import SmokeFailure, exercise_worker
from replay_environment import (SUPERVISED_FIXTURE_SHARED_SOURCES, publish_bytes_exclusive, require_fixture_rejection,
                                sdk_pin_version, stage_and_verify_sdk_pin, stage_source_file, verify_empty_cache,
                                verify_prepared_closure)
from worker_payload import (PURE_LIBRARY, WORKER_ASSEMBLY, WORKER_DEPS_FILE, WORKER_OUTPUT_DIRECTORY, WORKER_PREFIX,
                            WORKER_RUNTIME_CONFIG, open_worker_package_pair, worker_payload_manifest)


HERE = Path(__file__).resolve().parent
PURE = PURE_LIBRARY.removesuffix('.dll')
ADAPTER = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak'
OIDC = 'ForgeTrust.AppSurface.Auth.AspNetCore.Oidc'
NUGET = 'https://api.nuget.org/v3/index.json'
HOST = 'PackageConsumer'
WEB = 'SupervisedWeb'


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def isolated_environment(dotnet: Path, root: Path) -> dict[str, str]:
    """Start without ambient restore, MSBuild, runtime probing, credential or startup overrides."""
    packages = root / 'packages'
    packages.mkdir(mode=0o700)
    return dict(PATH=f'{dotnet.parent}:/usr/bin:/bin', HOME=str(root), TMPDIR=str(root),
                DOTNET_ROOT=str(dotnet.parent), DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_NOLOGO='1',
                NUGET_PACKAGES=str(packages), NUGET_HTTP_CACHE_PATH=str(root / 'http-cache'),
                NUGET_PLUGINS_CACHE_PATH=str(root / 'plugins'), NUGET_SCRATCH=str(root / 'scratch'))


def stage_project(directory: Path, name: str, version: str) -> dict[str, str]:
    """Stage only sample sources. The host must resolve the pure library through the adapter."""
    if name == WEB:
        sdk = 'Microsoft.NET.Sdk.Web'
        packages = (PURE, OIDC)
        sources = ['supervised-web/Program.cs', *SUPERVISED_FIXTURE_SHARED_SOURCES]
    else:
        sdk = 'Microsoft.NET.Sdk'
        packages = (ADAPTER,)
        sources = ['package-consumer/Program.cs', 'integrated-host/IntegratedHost.cs', 'SeedReceipt.cs']
    hashes = {path: stage_source_file(HERE / path, directory / Path(path).name) for path in sources}
    references = ''.join(f'<PackageReference Include="{package}" Version="[{version}]" />' for package in packages)
    project = f'''<Project Sdk="{sdk}">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <UseAppHost>false</UseAppHost>
    <UseSharedCompilation>false</UseSharedCompilation>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>{references}</ItemGroup>
</Project>
'''.encode()
    (directory / f'{name}.csproj').write_bytes(project)
    hashes[f'{name}.csproj'] = digest(project)
    return hashes


def require_runtime_only(names) -> None:
    """Keep Aspire hosting, the adapter and AppHost dependencies out of web and worker graphs."""
    for name in names:
        if name.casefold().startswith(('aspire.', 'forgetrust.appsurface.aspire', ADAPTER.casefold())):
            raise SmokeFailure('unexpected hosting dependency')


def verify_web_dependencies(names) -> None:
    """Allow Core via Auth, while keeping private worker and CLI dependencies out of the web host."""
    require_runtime_only(names)
    if any(name.split('/')[0].casefold() in ('clifx', 'forgetrust.appsurface.console') for name in names):
        raise SmokeFailure('worker CLI dependency leaked to web')


def verify_graph(assets: dict, packages: Path, source: str, name: str, version: str) -> dict[str, str]:
    """Check effective sources, installed metadata, dependency edges and all coordinated versions."""
    restore = assets['project']['restore']
    if (set(restore['sources']) != {source} or set(assets['packageFolders']) != {str(packages)}
            or restore.get('fallbackFolders') or any(x.get('projectReferences') for x in restore['frameworks'].values())):
        raise SmokeFailure('unexpected restore input')
    libraries = assets['libraries']
    graph = assets['targets']['net10.0']
    required = (PURE, ADAPTER if name == HOST else OIDC)
    if set(graph) != set(libraries) or not all(f'{package}/{version}' in graph for package in required):
        raise SmokeFailure('missing required package')
    if name == HOST:
        if PURE not in graph[f'{ADAPTER}/{version}']['dependencies']:
            raise SmokeFailure('adapter is missing its pure dependency')
    else:
        verify_web_dependencies(libraries)
    inventory = {}
    for key, library in libraries.items():
        package, resolved = key.split('/')
        if package.casefold().startswith('forgetrust.appsurface.') and resolved != version:
            raise SmokeFailure('inconsistent coordinated version')
        if (library['type'] != 'package' or library['path'] != key.lower()
                or any(part in ('', '.', '..') for part in (package, resolved))):
            raise SmokeFailure('expected a package-only graph')
        metadata = json.loads((packages / library['path'] / '.nupkg.metadata').read_bytes())
        if metadata['source'] != source or metadata['contentHash'] != library['sha512']:
            raise SmokeFailure('unexpected installed package provenance')
        inventory[key] = library['sha512']
    return inventory


def verify_dependencies(payload: dict[str, bytes]) -> None:
    """Require every published runtime dependency, including nested RID and satellite files."""
    deps = json.loads(payload[WORKER_DEPS_FILE])
    graph = deps['targets'][deps['runtimeTarget']['name']]
    if not any(key.startswith(WORKER_ASSEMBLY + '/') for key in graph):
        raise SmokeFailure('worker absent from dependency manifest')
    require_runtime_only(key for key in graph if not key.startswith(WORKER_ASSEMBLY + '/'))
    for library in graph.values():
        for dependency, version in library.get('dependencies', {}).items():
            if f'{dependency}/{version}' not in graph:
                raise SmokeFailure('unresolved worker dependency')
        for kind in ('runtime', 'native', 'resources', 'runtimeTargets'):
            for path, metadata in library.get(kind, {}).items():
                if path.endswith('/_._'):
                    continue
                destination = Path(path).name
                if kind == 'resources':
                    destination = metadata['locale'] + '/' + destination
                elif kind == 'runtimeTargets':
                    destination = path
                if destination not in payload:
                    raise SmokeFailure('worker runtime dependency missing')


def archive(cache: Path, package: str, version: str) -> Path:
    return cache / package.lower() / version / f'{package.lower()}.{version}.nupkg'


def verify_source(package, name: str, version: str, commit: str) -> None:
    """Match the package identity and Git revision in the same snapshot used to load the worker."""
    specs = [item for item in package.infolist() if item.filename.lower().endswith('.nuspec')]
    if len(specs) != 1 or specs[0].filename != name + '.nuspec':
        raise SmokeFailure('ambiguous package metadata')
    root = ElementTree.fromstring(package.read(specs[0]))
    metadata, = root.findall('{*}metadata')
    repo, = metadata.findall('{*}repository')
    if ([node.text for node in metadata.findall('{*}id')] != [name]
            or [node.text for node in metadata.findall('{*}version')] != [version]
            or repo.get('type') != 'git' or repo.get('commit') != commit
            or repo.get('url') != 'https://github.com/forge-trust/AppSurface'):
        raise SmokeFailure('package source identity mismatch')


def inspect_pair(cache: Path, args, receipt: dict) -> None:
    """Bind the worker manifest and both host libraries to the exact restored archive snapshots."""
    with open_worker_package_pair(archive(cache, PURE, args.version), archive(cache, ADAPTER, args.version)) as pair:
        if pair.pure_sha256 != args.pure_sha256 or pair.adapter_sha256 != args.adapter_sha256:
            raise SmokeFailure('archive identity mismatch')
        verify_source(pair.pure_package, PURE, args.version, args.source_commit)
        verify_source(pair.adapter_package, ADAPTER, args.version, args.source_commit)
        receipt['sourceCommit'] = args.source_commit
        pure, payload = pair.read_payload()
        verify_dependencies(payload)
        adapter = pair.adapter_package.read(f'lib/net10.0/{ADAPTER}.dll')
        receipt['archiveSha256'] = {PURE: pair.pure_sha256, ADAPTER: pair.adapter_sha256}
        receipt['librarySha256'] = {PURE: digest(pure), ADAPTER: digest(adapter)}
        receipt['workerSha256'] = worker_payload_manifest(payload)


def check_output(output: Path, name: str, receipt: dict) -> None:
    """Verify files copied by the SDK without extracting an overlay into the consumer."""
    for package in ((PURE, ADAPTER) if name == HOST else (PURE,)):
        if digest((output / f'{package}.dll').read_bytes()) != receipt['librarySha256'][package]:
            raise SmokeFailure('output library mismatch')
    if name == HOST:
        verify_prepared_closure(output / WORKER_OUTPUT_DIRECTORY, receipt['workerSha256'])
    else:
        verify_web_dependencies(json.loads((output / f'{name}.deps.json').read_bytes())['libraries'])


def run_sdk(dotnet: Path, project: Path, env: dict[str, str], command: list[str]) -> subprocess.CompletedProcess:
    """Keep the success and incomplete-package builds on the same isolated SDK settings."""
    return subprocess.run([dotnet, *command, '-nr:false', '-m:1'], cwd=project, env=env,
                          capture_output=True, text=True, timeout=240, stdin=subprocess.DEVNULL)


def prepare_consumer(root: Path, name: str, args, pin: bytes, receipt: dict) -> None:
    """Restore one clean consumer, verify before compilation, then discard its entire build tree."""
    source = NUGET if args.nuget_org else str(args.feed)
    with tempfile.TemporaryDirectory(dir=root) as temporary:
        project = Path(temporary) / 'project'
        project.mkdir()
        env = isolated_environment(args.dotnet, Path(temporary))
        cache = Path(env['NUGET_PACKAGES'])
        stage_and_verify_sdk_pin(args.dotnet, project, pin)
        receipt['sources'].update(stage_project(project, name, args.version))
        config = project / 'NuGet.Config'
        config.write_text('<configuration><packageSources><clear />'
                          f'<add key="only" value={quoteattr(source)} /></packageSources>'
                          '<fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>')
        assets = project / 'obj/project.assets.json'
        output = root / name
        verify_empty_cache(cache)
        build = ['build', '-c', 'Release', '--no-restore']
        built = project / 'bin/Release/net10.0'
        for command in (['restore', '--configfile', config.name, '--no-http-cache'], build,
                        ['publish', '-c', 'Release', '--no-build', '--no-restore', '-o', str(output)]):
            stage = command[0]
            receipt['stage'] = f'{name}-{stage}'
            result = run_sdk(args.dotnet, project, env, command)
            if result.returncode:
                receipt['sdkExit'] = result.returncode
                receipt['sdkCodes'] = sorted(set(re.findall(r'\b(?:NU|MSB|NETSDK|CS|ASKEYC)\d{3,5}\b',
                                                             result.stdout + result.stderr)))
                raise SmokeFailure('SDK command failed')
            receipt['stage'] = f'{name}-{stage}-verification'
            graph = verify_graph(json.loads(assets.read_bytes()), cache, source, name, args.version)
            if stage == 'restore':
                receipt['packagesSha512'][name] = graph
                receipt.setdefault('packagesSha256', {})[name] = {
                    key: digest(archive(cache, *key.split('/')).read_bytes()) for key in graph
                }
                if name == HOST:
                    inspect_pair(cache, args, receipt)
                elif digest(archive(cache, PURE, args.version).read_bytes()) != args.pure_sha256:
                    raise SmokeFailure('web restored a different pure package')
            else:
                if graph != receipt['packagesSha512'][name]:
                    raise SmokeFailure('changed restore graph')
                check_output(output if stage == 'publish' else built, name, receipt)
        if name == HOST:
            receipt['stage'] = 'incomplete-worker'
            # Only the disposable, restored installation is damaged for this control.
            installed = archive(cache, ADAPTER, args.version).parent / WORKER_PREFIX
            (installed / WORKER_RUNTIME_CONFIG).rename(Path(temporary) / WORKER_RUNTIME_CONFIG)
            failure = run_sdk(args.dotnet, project, env, build)
            expected = ('error ASKEYC022: The installed AppSurface Keycloak package is missing '
                        f'the realm-ready worker file {WORKER_RUNTIME_CONFIG}.')
            if failure.returncode == 0 or expected not in failure.stdout:
                raise SmokeFailure('incomplete worker was not diagnosed')
            check_output(built, name, receipt)
            receipt['missingPayload'] = dict(code='ASKEYC022', exit=failure.returncode)


def run(args, receipt: dict) -> None:
    """Run both SDK outputs from an unrelated working directory with empty runtime caches."""
    if not re.fullmatch(r'\d+\.\d+\.\d+(?:-[a-z0-9-]+(?:\.[a-z0-9-]+)*)?', args.version, re.ASCII):
        raise SmokeFailure('expected one normalized coordinated version')
    if not all(re.fullmatch('[a-f0-9]{64}', x) for x in (args.pure_sha256, args.adapter_sha256)):
        raise SmokeFailure('expected SHA-256 inputs')
    if not re.fullmatch('[a-f0-9]{40}', args.source_commit):
        raise SmokeFailure('expected exact Git commit')
    if not args.nuget_org:
        args.feed = args.feed.resolve(strict=True)
        if not args.feed.is_dir():
            raise SmokeFailure('local feed must be a directory')
    args.dotnet = args.dotnet.resolve(strict=True)
    pin = (HERE.parents[1] / 'global.json').read_bytes()
    receipt.update(version=args.version, sdk=sdk_pin_version(pin), platform=[platform.system(), platform.machine()],
                   sources={'global.json': digest(pin)}, packagesSha512={})
    for script in ('package_consumer.py', 'package_worker.py', 'replay_environment.py', 'worker_payload.py'):
        receipt['sources'][script] = digest((HERE / script).read_bytes())
    with tempfile.TemporaryDirectory(prefix='i888-consumer-') as temporary:
        root = Path(temporary).resolve()
        if root.is_relative_to(HERE.parents[1]):
            raise SmokeFailure('consumer must be outside the source tree')
        for name in (HOST, WEB):
            prepare_consumer(root, name, args, pin, receipt)
        for inventory in (receipt['packagesSha256'], receipt['packagesSha512']):
            if any(inventory[HOST][key] != inventory[WEB][key]
                   for key in inventory[HOST].keys() & inventory[WEB].keys()):
                raise SmokeFailure('consumers restored conflicting package identities')
        receipt['stage'] = 'web-configuration-rejection'
        cwd = root / 'runtime'
        cwd.mkdir()
        env = isolated_environment(args.dotnet, cwd)
        (cwd / 'invalid.json').write_text('{}')
        result = subprocess.run([args.dotnet, root / WEB / f'{WEB}.dll', 'invalid.json'], env=env, cwd=cwd,
                                text=True, capture_output=True, timeout=30, stdin=subprocess.DEVNULL)
        require_fixture_rejection('web', result, exit_code=2, stage='configuration', error_type='InvalidDataException')
        receipt['stage'] = 'worker-reconciliation'
        receipt['workerCases'] = exercise_worker(args.dotnet, root / HOST, cwd, env)
        check_output(root / HOST, HOST, receipt)
        verify_empty_cache(Path(env['NUGET_PACKAGES']))
        receipt['emptyRuntimeCache'] = True
    receipt.update(stage='complete', passed=True)


def main() -> int:
    """Reserve fresh evidence and publish only bounded, nonsecret observations on failure."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True)
    parser.add_argument('--version', required=True)
    parser.add_argument('--source-commit', required=True, help='Exact reviewed Git revision in both package manifests')
    parser.add_argument('--pure-sha256', required=True)
    parser.add_argument('--adapter-sha256', required=True)
    parser.add_argument('--evidence', type=Path, required=True)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument('--feed', type=Path, help='Local rehearsal only')
    mode.add_argument('--nuget-org', action='store_true', help='Use only nuget.org after authorization and release')
    args = parser.parse_args()
    receipt = dict(schema=1, passed=False, stage='inputs', source=NUGET if args.nuget_org else 'local-rehearsal',
                   scope='synthetic-loopback')
    try:
        args.evidence.mkdir(mode=0o700, parents=True, exist_ok=False)
        try:
            run(args, receipt)
        except Exception as error:
            receipt['errorType'] = type(error).__name__
            if isinstance(error, SmokeFailure):
                receipt['reason'] = str(error)
        publish_bytes_exclusive(args.evidence / 'receipt.json', json.dumps(receipt, indent=2).encode())
    except OSError:
        print('E13 evidence unavailable. Supply a fresh writable evidence directory.', file=sys.stderr)
        return 1
    if not receipt['passed']:
        reason = receipt.get('reason', receipt['errorType'])
        print(f"E13 failed at {receipt['stage']} ({reason}). Check the SDK, package pins and fixture contract before retrying.",
              file=sys.stderr)
        return 1
    print(f"E13 {receipt['source']} synthetic package smoke passed.")
    return 0


if __name__ == '__main__':
    sys.exit(main())
