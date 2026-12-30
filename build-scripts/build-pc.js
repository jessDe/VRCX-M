const { spawnSync } = require('node:child_process');

// Use the same native targets as the desktop release workflow. The web
// bundle lives in build/html for both CEF and Electron.
const windows = process.platform === 'win32';
const project = windows ? 'VRCX-Cef' : 'VRCX-Electron';
const platform = !windows && process.arch === 'arm64' ? 'ARM64' : 'x64';
const result = spawnSync(
    'dotnet',
    ['build', `Dotnet/${project}.csproj`, '-c', 'Release', `-p:Platform=${platform}`, ...process.argv.slice(2)],
    { stdio: 'inherit' }
);
if (result.error) throw result.error;
process.exitCode = result.status ?? 1;
