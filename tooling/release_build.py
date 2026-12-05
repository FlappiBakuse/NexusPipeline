"""Build a source-bound Host candidate with the existing product assemblers."""
import argparse
from base64 import b64decode
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import time
from types import SimpleNamespace

from ci_assets import desktop_archive, download
from ci_build import external, package_plugins
from ci_plan import plugins, source_identity
from release_check import create_host, producer
from release_github import GitHub
from release_provenance import require, sha, verify_source
from version_guard import emit as emit_versions, inspect as inspect_versions


def build(args):
    host = args.source_root.resolve(strict=True)
    partner = args.partner_root.resolve(strict=True)
    require(not emit_versions(inspect_versions(host, full=True)), 'Host version guard failed')
    control = producer('host')
    source = source_identity(host, sha(args.source_commit))
    plugin_source = source_identity(partner, sha(args.partner_commit))
    api = GitHub(token=None)
    verify_source(api.fetch, control['repository'], source, branch='main')
    verify_source(api.fetch, 'FlappiBakuse/NexusPipeline-Plugins', plugin_source, branch='main')
    output = external(host, partner, args.output)
    report = dict(status='RUNNING', source=source, partner=plugin_source, commands=[])
    environment = os.environ.copy()
    environment.pop('NEXUS_SIGNING_KEY', None)
    temporary = output / 'tmp'
    temporary.mkdir()
    environment.update(TEMP=str(temporary), TMP=str(temporary), PYTHONDONTWRITEBYTECODE='1')
    environment.setdefault('npm_config_cache', str(output / 'cache/npm'))

    def save():
        (output / 'build.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')

    def run(label, command, cwd):
        start = time.monotonic()
        log = output / (label + '.log')
        with log.open('w', encoding='utf-8') as stream:
            result = subprocess.run(command, cwd=cwd, env=environment, stdout=stream, stderr=subprocess.STDOUT)
        report['commands'].append(dict(label=label, command=command, cwd=str(cwd), exitCode=result.returncode,
                                       seconds=time.monotonic() - start, log=str(log)))
        save()
        require(result.returncode == 0, 'Host candidate input failed: ' + label)
        return log.read_text(encoding='utf-8')

    def python(label, repository, script, *arguments):
        return run(label, [sys.executable, '-B', str(repository / script), *map(str, arguments)], repository)

    key = output / 'signing-key.der'
    try:
        encoded_key = os.environ.get('NEXUS_SIGNING_KEY')
        require(bool(encoded_key), 'Production signing identity is not configured')
        try:
            signing_key = b64decode(encoded_key, validate=True)
        except ValueError as error:
            raise ValueError('Production signing identity must be base64-encoded PKCS#8 DER') from error
        trust = json.loads((host / 'src/platform/Security/release-trust.json').read_bytes())
        require(trust.get('state') != 'unconfigured', 'Production release trust is not configured')
        build_root = output / 'host-build'
        python('host-production', host, 'tooling/nexus.py', 'build', '--profile', 'production', '--output', build_root,
               '--git-commit', args.source_commit)
        compile_receipt = build_root / 'runs' / json.loads((build_root / 'build-receipt.json').read_bytes())['runId'] / 'build-receipt.json'
        package_plugins(python, run, host, partner, build_root, output, sorted(plugins(partner)), report,
                        git_commit=args.partner_commit, jobs=args.jobs, maa_archive=args.maa_archive, release=True)
        digest = lambda path: hashlib.sha256(path.read_bytes()).hexdigest()
        sdk = Path(report['sdkReceipt'])
        package_set = output / 'package-set.json'
        package_set.write_text(json.dumps(dict(status='PASS', sdkReceiptSha256=digest(sdk), runs=[
            dict(label=item['extensionId'] + '-package', receipt=item['receipt'], sha256=digest(Path(item['receipt'])))
            for item in report['packages']]), indent=2) + '\n', encoding='utf-8')
        with key.open('xb') as stream:
            stream.write(signing_key)
        python('signed-bundle', host, 'tooling/release_catalog.py', '--package-set', package_set,
            '--distribution-catalog', partner / 'catalog.json', '--output', output / 'store', '--key', key,
            '--node', 'node', '--key-id', args.key_id, '--metadata-root', args.metadata_root,
            '--artifact-root', args.artifact_root, '--generation', args.generation, '--sequence', args.sequence,
            '--published-at', args.published_at, '--profile', 'production')
        key.unlink()
        archive = args.electron_archive or desktop_archive(host, output / 'binary-inputs')
        python('product-publish', host, 'tooling/nexus.py', 'product-publish', '--profile', 'production',
               '--build-root', build_root, '--output', output / 'publication', '--runtime-archive', archive,
               '--build-receipt', compile_receipt, '--jobs', args.jobs)
        python('product-assemble', host, 'tooling/nexus.py', 'product-assemble', '--publication-root', output / 'publication',
               '--output', output / 'application', '--bundle-root', output / 'store')
        installer = download('https://github.com/jrsoftware/issrc/releases/download/is-6_7_3/innosetup-6.7.3.exe',
            output / 'binary-inputs/inno.exe', '9c73c3bae7ed48d44112a0f48e66742c00090bdb5bef71d9d3c056c66e97b732', size=None)
        compiler = output / 'compiler'
        run('installer-compiler', [str(installer), '/PORTABLE=1', '/DIR=' + str(compiler), '/VERYSILENT',
                                  '/SUPPRESSMSGBOXES', '/NORESTART'], output)
        python('product-assets', host, 'tooling/product_assets.py', '--assembly-root', output / 'application',
               '--output', output / 'assets', '--compiler', compiler / 'ISCC.exe')
        result = create_host(SimpleNamespace(source_root=host, partner_root=partner, source_commit=args.source_commit,
            partner_commit=args.partner_commit, assets_receipt=output / 'assets/assets-receipt.json', output=output / 'candidate'))
        report.update(result)
        return report
    except Exception as error:
        report.update(status='FAIL', error=str(error))
        raise
    finally:
        if key.exists():
            key.unlink()
        save()


def release_arguments(parser):
    for name in ('source-commit', 'partner-commit', 'key-id', 'metadata-root', 'artifact-root', 'generation', 'sequence', 'published-at'):
        parser.add_argument('--' + name, required=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('source-root', 'partner-root', 'output'):
        parser.add_argument('--' + name, type=Path, required=True)
    release_arguments(parser)
    parser.add_argument('--jobs', type=int, default=2)
    parser.add_argument('--electron-archive', type=Path)
    parser.add_argument('--maa-archive', type=Path)
    print(json.dumps(build(parser.parse_args()), indent=2))


if __name__ == '__main__':
    main()
