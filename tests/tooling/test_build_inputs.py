import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'tooling'))
from build_inputs import project_inputs, solution_inputs, web_inputs
from frozen_build import reuse_build, save_build
from source_snapshot import digest, write_json, export_source
from build_product import build_environment, build_product, update_export
from binary_inputs import capture_binary_inputs, verify_binary_inputs
from sdk_locks import verify_native_lock
from test_selection import select_tests
from web_artifacts import artifact_records, reuse_web


class BuildInputTests(unittest.TestCase):
    def setUp(self):
        self.scope = tempfile.TemporaryDirectory(prefix='build-inputs-', dir=os.environ['NEXUS_TEST_ROOT'])
        self.root = Path(self.scope.name) / 'repository'
        self.root.mkdir()
        subprocess.run(['git', 'init', '--initial-branch=next', str(self.root)], check=True, capture_output=True)
        values = {'NexusPipeline.slnx': '<Solution><Project Path="app/App.csproj" /></Solution>',
            'Directory.Build.props': '<Project />', 'Directory.Build.targets': '<Project />',
            'NuGet.Config': '<configuration />', 'global.json': '{}',
            'app/App.csproj': '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../lib/Lib.csproj" />'
                '<Compile Include="../shared/*.cs" /><EmbeddedResource Include="../assets/*.json" /></ItemGroup></Project>',
            'app/App.cs': 'class App {}', 'lib/Lib.csproj': '<Project Sdk="Microsoft.NET.Sdk" />',
            'lib/Lib.cs': 'class Lib {}', 'shared/Shared.cs': 'class Shared {}', 'assets/input.json': '{}',
            'tooling/build_product.py': 'pass\n', 'tooling/web_build.py': 'pass\n',
            'tooling/frontend_syntax.mjs': 'export {};', 'tooling/frontend_boundaries.mjs': 'export {};',
            'tooling/frontend_lint.mjs': 'export {};', 'tooling/code_lint.py': 'pass\n',
            'tooling/generated_sources.json': '{}', 'apps/web/package.json': '{}',
            'apps/web/package-lock.json': '{}', 'apps/web/src/main.ts': 'export {};',
            'apps/desktop/startup-content.css': 'html {}', 'apps/desktop/nexuspipeline.ico': 'icon fixture bytes',
            'sdk/frontend/src/index.ts': 'export {};'}
        for name, text in values.items():
            self.write(name, text)
        self.environment = {'PATH': os.environ.get('PATH', os.environ.get('Path', ''))}
        resolver = patch('build_inputs.resolve_sdk', return_value={'path': 'dotnet', 'version': '10.0.100'})
        self.sdk = resolver.start()
        self.addCleanup(resolver.stop)

    def tearDown(self):
        self.scope.cleanup()

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding='utf-8')

    def inputs(self):
        return solution_inputs(self.root, 'test', self.environment, projects=None, source_records=None, sdk=None, verified_files=None, runtime_identifier=None)

    def test_tracks_external_plugin_fixtures(self):
        self.write('NexusPipeline.slnx', '<Solution><Project Path="app/OwnedWriter.csproj" /></Solution>')
        self.write('app/OwnedWriter.csproj', '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>'
                   '<Compile Include="$(NexusPluginFixturesRoot)/owned-writer/*.cs" />'
                   '</ItemGroup></Project>')
        fixtures = self.root.parent / 'plugins' / 'owned-writer'
        fixtures.mkdir(parents=True)
        fixture = fixtures / 'Fixture.cs'
        fixture.write_bytes(b'class Fixture {}')
        environment = build_environment(self.root.parent / 'slot')
        fixture_variable = 'NEXUSPLUGINFIXTURESROOT' if os.name == 'nt' else 'NexusPluginFixturesRoot'
        environment[fixture_variable] = str(fixtures.parent)
        inputs = solution_inputs(self.root, 'test', environment, ['OwnedWriter'], source_records=None, sdk=None, verified_files=None, runtime_identifier=None)
        self.assertEqual([{'path': str(fixture), 'sizeBytes': fixture.stat().st_size,
                           'sha256': digest(fixture.read_bytes())}], inputs['pluginFixtureInputs'])
        fixture.write_bytes(b'class Fixture { int value; }')
        changed = solution_inputs(self.root, 'test', environment, ['OwnedWriter'], source_records=None, sdk=None, verified_files=None, runtime_identifier=None)
        self.assertNotEqual(inputs['sha256'], changed['sha256'])

    def test_scopes_projects(self):
        self.write('other/Other.csproj', '<Project Sdk="Microsoft.NET.Sdk" />')
        self.write('other/Other.cs', 'class Other {}')
        self.write('NexusPipeline.slnx', '<Solution><Project Path="app/App.csproj" /><Project Path="other/Other.csproj" /></Solution>')
        output = self.root.parent / 'slot'
        selected = ['App']
        self.seed_build(output, selected)
        self.assertTrue(reuse_build(self.root, output, group=None, projects=None, verified_source=None, runtime_identifier=None))
        self.write('other/Other.cs', 'class Other { int changed; }')
        self.assertFalse(reuse_build(self.root, output, group=None, projects=None, verified_source=None, runtime_identifier=None))
        self.assertTrue(reuse_build(self.root, output, projects=selected, group=None, verified_source=None, runtime_identifier=None))
        with patch.object(os, 'environ', {**os.environ, 'MSBuildSDKsPath': 'changed-sdk-root'}):
            self.assertFalse(reuse_build(self.root, output, projects=selected, group=None, verified_source=None, runtime_identifier=None))
        changes = {
            'lib/Lib.cs': 'class Lib { int changed; }',
            'shared/New.cs': 'class New {}',
            'assets/input.json': '{"changed": true}',
            'lib/packages.lock.json': '{"version": 1}',
            '.editorconfig': 'root = true\n[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n',
            'Directory.Packages.props': '<Project><ItemGroup><PackageVersion Include="Example" Version="1" /></ItemGroup></Project>',
        }
        for name, content in changes.items():
            path = self.root / name
            before = path.read_bytes() if path.exists() else None
            self.write(name, content)
            self.assertFalse(reuse_build(self.root, output, projects=selected, group=None, verified_source=None, runtime_identifier=None), name)
            if before is None:
                path.unlink()
            else:
                path.write_bytes(before)
        self.assertTrue(reuse_build(self.root, output, projects=selected, group=None, verified_source=None, runtime_identifier=None))

    def test_refuses_unknown(self):
        self.write('app/App.csproj', '<Project><Import Project="unknown.props" /></Project>')
        output = self.root.parent / 'slot'
        exported, _, _ = self.seed_build(output)
        self.assertFalse(reuse_build(self.root, output, group=None, projects=None, verified_source=None, runtime_identifier=None))
        value = self.inputs()
        frozen = Path(exported['exportRoot'])
        records = json.loads(Path(exported['sourceManifestPath']).read_bytes())['files']
        actual = solution_inputs(frozen, 'test', self.environment, source_records=records, projects=None, sdk=None, verified_files=None, runtime_identifier=None)
        self.assertEqual(value['sha256'], actual['sha256'])
        (frozen / 'shared/Shared.cs').write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'Frozen build source bytes changed'):
            solution_inputs(frozen, 'test', self.environment, source_records=records, projects=None, sdk=None, verified_files=None, runtime_identifier=None)
        (frozen / 'extra.cs').write_bytes(b'unowned')
        with self.assertRaisesRegex(ValueError, 'Frozen build source file set changed'):
            solution_inputs(frozen, 'test', self.environment, source_records=records, projects=None, sdk=None, verified_files=None, runtime_identifier=None)

    def test_tracks_maintenance_and_uninstaller_bindings(self):
        names = ('NexusPipeline.Maintenance', 'NexusPipeline.Uninstaller')
        self.write('NexusPipeline.slnx', '<Solution><Project Path="app/App.csproj" />' +
                   ''.join(f'<Project Path="{name}/{name}.csproj" />' for name in names) + '</Solution>')
        for name, image in zip(names, ('Host', 'Installer')):
            manifest = ("<PropertyGroup><ApplicationManifest Condition=\"'$(NexusTestHost)' == 'true' and "
                        "'$(NexusRequireAdministrator)' != 'true'\">test.manifest</ApplicationManifest></PropertyGroup>"
                        if image == 'Host' else '')
            self.write(f'{name}/{name}.csproj', f'<Project Sdk="Microsoft.NET.Sdk">{manifest}<ItemGroup>'
                       f'<AssemblyMetadata Include="Nexus.{image}Sha256" Value="$(Nexus{image}Sha256)" />'
                       '</ItemGroup></Project>')
        self.write(f'{names[0]}/test.manifest', 'test execution level')
        baseline = self.inputs()
        self.assertEqual([], baseline['conservativeReasons'])
        for property_name, value, name in (('NexusHostSha256', '0' * 64, names[0]),
                                          ('NexusInstallerSha256', '1' * 64, names[1]),
                                          ('NexusRequireAdministrator', 'true', names[0])):
            with self.subTest(property_name=property_name):
                before = solution_inputs(self.root, 'test', self.environment, [name], source_records=None, sdk=None, verified_files=None, runtime_identifier=None)
                unrelated = solution_inputs(self.root, 'test', self.environment, ['App'], source_records=None, sdk=None, verified_files=None, runtime_identifier=None)
                with patch.dict(self.environment, {property_name.upper(): value}):
                    changed = solution_inputs(self.root, 'test', self.environment, [name], source_records=None, sdk=None, verified_files=None, runtime_identifier=None)
                    self.assertNotEqual(before['sha256'], changed['sha256'])
                    self.assertEqual(unrelated, solution_inputs(self.root, 'test', self.environment, ['App'], source_records=None, sdk=None, verified_files=None, runtime_identifier=None))

        project = f'{names[0]}/{names[0]}.csproj'
        for item in ('<AssemblyMetadata Include="Nexus.HostSha256" Value="$(Unexpected)" />',
                     '<AssemblyMetadata Include="Nexus.HostSha256" Value="$(NexusHostSha256)" Condition="true" />'):
            with self.subTest(item=item):
                self.write(project, f'<Project><ItemGroup>{item}</ItemGroup></Project>')
                self.assertTrue(self.inputs()['conservativeReasons'])

    def test_build_entry_reuses_only_covered_subset(self):
        boundaries = 'NexusPipeline.Boundaries'
        self.write('tooling/boundaries/NexusPipeline.Boundaries.csproj', '<Project Sdk="Microsoft.NET.Sdk" />')
        self.write('other/Other.csproj', '<Project Sdk="Microsoft.NET.Sdk" />')
        self.write('other/Other.cs', 'class Other {}')
        self.write('NexusPipeline.slnx', '<Solution><Project Path="app/App.csproj" />'
                   '<Project Path="lib/Lib.csproj" />'
                   '<Project Path="other/Other.csproj" />'
                   '<Project Path="tooling/boundaries/NexusPipeline.Boundaries.csproj" /></Solution>')
        output = self.root.parent / 'slot'
        other_artifact = 'Other/release/Other.dll'
        stale_binary = output / 'build/bin' / other_artifact
        self.sdk.return_value['directory'] = str(self.root)
        _, original, _ = self.seed_build(output, ['App', 'Other', boundaries], extra_outputs=[other_artifact])
        self.write('other/Other.cs', 'class Other { int changed; }')
        with patch('build_product.resolve_sdk', self.sdk), patch('build_product.check_source', return_value=0) as check, \
                patch('build_product.subprocess', wraps=subprocess) as native:
            # Git continues to run normally; this fixture has no compiled Boundaries executable.
            native.run.side_effect = lambda *args, **kwargs: subprocess.CompletedProcess(args[0], 0) \
                if '--source-boundaries' in args[0] else subprocess.run(*args, **kwargs)
            native.Popen.side_effect = RuntimeError('native compilation required')
            self.assertEqual(0, build_product(self.root, output, 'test', ['App'], source=None, runtime_identifier=None, jobs=None))
            check.assert_called_once()
            native.Popen.assert_not_called()
            result = json.loads((output / 'build-receipt.json').read_bytes())
            self.assertEqual(str(original), result['reusedCompilation']['path'])
            self.assertIsNone(result['command'])
            self.assertEqual(['App', 'Lib', boundaries], result['componentInputs']['projectNames'])
            self.assertEqual(0, build_product(self.root, output, 'test', ['App'], source=None, runtime_identifier=None, jobs=None))
            native.Popen.assert_not_called()
            self.assertTrue(stale_binary.is_file())
            with self.assertRaisesRegex(RuntimeError, 'native compilation required'):
                build_product(self.root, output, 'test', ['Other'], source=None, runtime_identifier=None, jobs=None)

    def test_checks_browser(self):
        output = Path(self.scope.name) / 'web'
        dist = output / 'dist'
        dist.mkdir(parents=True)
        (dist / 'main.js').write_bytes(b'browser-output')
        original = output / 'runs/original/compiled.json'
        component = web_inputs(self.root, self.environment, verified_files=None)
        receipt = {'status': 'PASS', 'componentInputs': component, 'output': str(dist), 'artifacts': artifact_records(dist)}
        write_json(original, receipt)
        receipt.update(originalReceipt=str(original), originalReceiptSha256=digest(original.read_bytes()))
        write_json(output / 'web-receipt.json', receipt)

        def cached():
            return reuse_web(output, web_inputs(self.root, self.environment, verified_files=None))

        self.write('apps/web/README.md', 'No browser input')
        self.environment.update(DOTNET_CLI_HOME='other-home', MSBuildSDKsPath='other-sdk', NUGET_PACKAGES='other-cache')
        self.assertIsNotNone(cached())
        for name in ('apps/web/package-lock.json', 'apps/web/src/asset.svg', 'sdk/frontend/src/index.ts',
                     'apps/desktop/startup-content.css', 'apps/desktop/nexuspipeline.ico',
                     'tooling/code_lint.py', 'tooling/frontend_lint.mjs',
                     'tooling/lint-baseline.json', 'tests/frontend/new.test.ts'):
            path = self.root / name
            before = path.read_bytes() if path.exists() else None
            self.write(name, '# changed\n' if path.suffix == '.py' else '// changed')
            self.assertIsNone(cached(), name)
            if before is None:
                path.unlink()
            else:
                path.write_bytes(before)
        for name in ('NODE_OPTIONS', 'VITE_API_URL', 'BROWSERSLIST_ENV'):
            with patch.dict(self.environment, {name: 'changed'}):
                self.assertIsNone(cached(), name)
        (dist / 'extra.js').write_bytes(b'unowned-output')
        with self.assertRaisesRegex(ValueError, 'artifact set or bytes changed'):
            cached()

    def seed_build(self, output, projects=None, *, extra_outputs=()):
        source = export_source(self.root, output, git_commit=None, captured=None)
        binary = output / 'build/bin/App/release/App.dll'
        binary.parent.mkdir(parents=True)
        binary.write_bytes(b'compiled-output')
        for relative in extra_outputs:
            artifact = output / 'build/bin' / relative
            artifact.parent.mkdir(parents=True)
            artifact.write_bytes(b'compiled-output')
        env = build_environment(output)
        component = solution_inputs(self.root, 'test', env, projects=None, source_records=None, sdk=None, verified_files=None, runtime_identifier=None)
        component.update(webInputs=web_inputs(self.root, env, verified_files=None)['sha256'], webArtifacts=[])
        original = output / 'runs/original/build-receipt.json'
        receipt = {'status': 'PASS', 'profile': 'test', 'runId': 'original', 'source': source,
            'componentInputs': component, 'binaryManifest': save_build(output, original.parent)}
        if projects:
            receipt['projectInputs'] = project_inputs(self.root, 'test', env, projects, component['webInputs'], [], source_records=None, sdk=None, verified_files=None, runtime_identifier=None)
        write_json(original, receipt)
        write_json(output / 'build-receipt.json', receipt)
        return source, original, binary

    def test_reuses_current(self):
        output = self.root.parent / 'slot'
        source, original, binary = self.seed_build(output)
        evidence = original.read_bytes()
        self.assertTrue(reuse_build(self.root, output, group=None, projects=None, verified_source=None, runtime_identifier=None))
        self.write('README.md', 'Unrelated documentation update')
        self.assertTrue(reuse_build(self.root, output, group=None, projects=None, verified_source=None, runtime_identifier=None))
        current = update_export(self.root, output, captured=None)
        self.assertNotEqual(source['sourceSnapshotHash'], current['sourceSnapshotHash'])
        self.assertTrue(reuse_build(self.root, output, group=None, projects=None, verified_source=None, runtime_identifier=None))
        binary_bytes = binary.read_bytes()
        binary.write_bytes(b'tampered-output')
        with self.assertRaisesRegex(ValueError, 'Frozen build artifacts changed'):
            reuse_build(self.root, output, group=None, projects=None, verified_source=None, runtime_identifier=None)
        binary.write_bytes(binary_bytes)
        (Path(current['exportRoot']) / 'app/App.cs').write_bytes(b'unowned-source-change')
        with self.assertRaisesRegex(ValueError, 'Frozen source export changed'):
            reuse_build(self.root, output, group=None, projects=None, verified_source=None, runtime_identifier=None)
        self.assertEqual(evidence, original.read_bytes())

    def test_tracks_dotnet_sdk(self):
        output = self.root.parent / 'slot'
        self.seed_build(output, ['App'])
        self.assertTrue(reuse_build(self.root, output, projects=['App'], group=None, verified_source=None, runtime_identifier=None))
        self.sdk.return_value = {'path': 'dotnet', 'version': '10.0.300'}
        self.assertFalse(reuse_build(self.root, output, projects=['App'], group=None, verified_source=None, runtime_identifier=None))

    def test_native_binary_manifest_is_rechecked_after_use(self):
        output = self.root.parent / 'slot'
        _, original, binary = self.seed_build(output, ['App'])
        manifest = json.loads(original.read_bytes())['binaryManifest']['path']
        records = json.loads(Path(manifest).read_bytes())
        run = self.root.parent / 'test'
        with patch('binary_inputs.hash_file', side_effect=AssertionError('Already verified input')):
            _, captured = capture_binary_inputs(output, run, 'fixture', ['App'], verified_records=records)
        self.assertEqual(records, captured)
        binary.write_bytes(b'tampered-output')
        with self.assertRaisesRegex(ValueError, 'binary input changed'):
            verify_binary_inputs(output, captured, ['App'])

    def test_native_lock_can_only_add_existing_package_identities(self):
        package = {'type': 'Direct', 'requested': '[1.0.0, )', 'resolved': '1.0.0', 'contentHash': 'locked'}
        portable = {'version': 1, 'dependencies': {'net10.0': {'Native': package}}}
        native = {'version': 1, 'dependencies': {**portable['dependencies'], 'net10.0/win-x64': {'Native': package}}}
        verify_native_lock(portable, native, 'win-x64')
        with self.assertRaisesRegex(ValueError, 'missing a requested runtime graph'):
            verify_native_lock(portable, portable, 'win-x64')
        with self.assertRaisesRegex(ValueError, 'unlocked runtime dependency'):
            verify_native_lock(portable, {**native, 'dependencies': {**portable['dependencies'],
                'net10.0/win-x64': {'Native': {**package, 'contentHash': 'changed'}}}}, 'win-x64')
        with self.assertRaisesRegex(ValueError, 'changed an existing dependency graph'):
            verify_native_lock(portable, {**native, 'dependencies': {**native['dependencies'], 'net10.0': {}}}, 'win-x64')

    def test_exact_storage_fixture_scope(self):
        root = Path(__file__).resolve().parents[2]
        managed = 'NexusPipeline.StorageTests.InstalledActivationTests.ReadsMovedInstallation'
        executable = 'NexusPipeline.StorageTests.RuntimeStorageTests.RecoversDatabaseAndRequiresExplicitConfirmation'
        expected = ['ManagedExtension', 'NexusPipeline.Host', 'NexusPipeline.StorageTests']
        self.assertEqual(expected, select_tests(root, 'storage', [managed, executable])['projects'])
        undeclared = 'NexusPipeline.StorageTests.InstalledActivationTests.ProtectsStartupEvidence'
        self.assertIn('OwnedWriter', select_tests(root, 'storage', [managed, undeclared])['projects'])


if __name__ == '__main__':
    unittest.main()
