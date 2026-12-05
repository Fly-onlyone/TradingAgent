---
tags: [desktop, operations, release]
---

# Desktop Release Pipeline

> Velopack builds the installer and update packages. Release Please owns the version. The release
> job is **off** until the repository variable `DESKTOP_RELEASE_ENABLED` is `true`.

## What it does

- **Version**: `<Version>` in `Directory.Build.props`, updated by Release Please (an XML
  extra-file in `release-please-config.json`). Do not edit it by hand.
- **`.github/workflows/desktop-package.yml`** publishes the app (Native AOT, win-x64) and runs
  `vpk pack` with package id `Fly.TradingAgent`. It runs three ways:
  - by hand (`workflow_dispatch`): packages are kept as a workflow artifact;
  - on a pull request that changes the workflow file: same, as a test of the packaging step;
  - called by `release-please.yml` with a release tag: packages are also attached to that GitHub
    release.
- **`.github/workflows/release-please.yml`** has the job `desktop-release`. It runs in the same
  workflow run that created the release, because a tag pushed with `GITHUB_TOKEN` does not start
  other workflows.
- **Updates in the app** (`VelopackUpdateService`): checks GitHub Releases 30 seconds after start
  and every 6 hours, downloads in the background, and applies the update on exit or from
  "Restart to update". It never restarts the app on its own.

## Secrets and variables

| Name | Kind | Effect when missing |
|---|---|---|
| `DESKTOP_RELEASE_ENABLED` | variable | Release job is skipped |
| `SENTRY_DSN` | secret | The build sends no crash reports |
| `SENTRY_AUTH_TOKEN` | secret | Debug symbols are not uploaded; crash reports show no line numbers |
| `WINDOWS_SIGN_PARAMS` | secret | Packages are unsigned; SmartScreen warns on first install |

## Gotchas

- Keep `VPK_VERSION` in the workflow equal to the Velopack package version in
  `Directory.Packages.props`.
- Debug symbols are built only when the workflow uploads them (a real release), and are deleted
  from the publish folder afterwards. The workflow fails if a `.pdb` is left.
- To test the update flow without publishing, set `TRADINGAGENT_UPDATE_SOURCE` to a folder of
  packages before starting an installed copy.
- The install folder is `%LOCALAPPDATA%\Fly.TradingAgent\`; data is elsewhere
  ([[Desktop Data Folder]]), so an uninstall keeps it.
- The packaging workflow also bundles the OKX trade kit into the app's folder (`build/trade-kit/bundle.ps1`; see [[Trade Kit Sidecar]]). It runs on a pull request that changes the workflow or `build/trade-kit`, so a broken bundle is caught before merge.
- The next step bundles the memory kit (Mem0 open source) next to the app as `memory-kit\`
  (`build/memory-kit/bundle.ps1 -OutputDirectory publish/memory-kit -NodeExe publish/atk/node/node.exe`;
  see [[Memory Service Sidecar]]). It runs after the trade kit's bundle because it runs with that
  bundle's Node: there is no second Node. The script installs from the lock file without install scripts,
  checks the registry signatures, checks the prebuilt `better-sqlite3` module against the SHA-256 in
  `build/memory-kit/better-sqlite3-win-x64.sha256` and ends with a smoke test of the bundle. The workflow
  also runs on a pull request that changes `build/memory-kit`.

## See also

- [[_index]]
- [[Release Please Workflow]]
- [[Desktop Crash Reporting]]
- [[Desktop Shell Behaviour]]
