# ReignServer local workflow

This public repository owns the local Reign server, shared contracts/helpers, native portrait tooling and release packaging. Its only publishing destination is https://github.com/Dwemer-Dynamics/ReignServer.git. Development targets unstable, beta promotion targets dev, and production/default is reign. Use one draft PR per repository and coordinate paired client/server promotion. Client source, credentials, campaigns, verification workspaces, built binaries, model downloads and bulk portrait payloads do not belong in Git.

For paired development, clone the public Reign repository beside this checkout and run scripts/Connect-Repositories.ps1. Follow ../Reign/AGENTS.md and obtain the Reign MCP validation plan before code changes. Use the shared canonical validation engine and its OS lease; never start a second server against the same runtime data or bypass provider/campaign gates. By default the Linux server runs inside the launcher's DwemerDistro WSL distro (for example `DwemerAI4Skyrim3`), managed by DwemerDistro Core's `ddistro_server` and the server's `scripts/distro-service.sh` hook; distro startup starts an activated Reign automatically. Alternative layout: a separately registered `ReignServer` WSL distro runs it under `reignctl` and `reignserver.service`. Windows is reserved for the game client and portrait renderer. All development and testing stay local. Preserve source/save identities and edit shared source here only.

Stage explicit reviewed paths only. Validate and audit both repositories before publication. Source publication is authorized when the user requests it; keep implementation PRs as drafts targeting unstable. A source PR does not establish clean-install or in-game acceptance.

Every publication of a completed build targeting unstable must retain the same qualified complete tester build as one local ZIP under `E:\CodexStorage\Projects\Reign`. Include the Linux server and installation system, full Reign mod with shared portraits, required Windows helper and latest HTML instructions with their local assets. Follow ../Reign/docs/agent/testing/RELEASE_PACKAGING.md and scripts/tester-package. Retain the paired commits, original validation reports and fingerprints, package inventory and verified ZIP SHA-256. Keep player state and credentials out of the package. Distribute it externally only to a destination the user separately authorizes.

Approved first-party shared portraits belong in the Reign client module at Reign/PortraitCache/_shared, with the tracked Reign/PortraitCache/shared-portrait-inventory.json. Deploy and package the verified module inventory; do not rely on a separate or machine-local first-party portrait payload.

## ReignServer WSL operations

### Work and build

- Confirm both sibling repositories' origins, branches, HEADs and dirty state before changes. Use the Reign client checkout as the canonical MCP workspace; edit public server source here. Compare current `unstable`, `dev` and `reign` heads before promotion rather than assuming channel parity.
- Read the installed `reign-server-wsl-deploy` skill when available; use `reign-full-deploy` for combined client/server work. The checked-in deployment entry point is `scripts/Deploy-LocalWsl.ps1`. See the paired client workflow for client builds, dependency/module inventory and portrait assets.
- For server changes that affect runtime files shared by startup, the HTTP server, the vector worker or maintenance commands, use the [runtime file access procedure](scripts/skills/reign-server-wsl-deploy/references/runtime-file-permissions.md). Probe affected paths as their actual process identities before dependent operations and after activation; preserve private keys and active locks.
- Obtain the canonical validation plan and status, use the current task UUID and manifest-selected scope, then produce the Linux artifact through the same build lease. Do not call `dotnet build`, `dotnet test`, MSBuild or verification executables directly. Documentation-only changes use the Tier 1 no-build plan.

```powershell
# Run from the Reign client checkout after obtaining its validation plan/status.
& .\ReignMcp\scripts\reign-validate.ps1 -Profile changed -ChangedPath $changedPaths -Restore -RequestingTaskId $env:CODEX_THREAD_ID
& .\ReignMcp\scripts\reign-validate.ps1 -LinuxServer -Restore -RequestingTaskId $env:CODEX_THREAD_ID
```

Use `product` for requested product-wide confidence and `all` where the manifest requires it. Select the same WSL distro for validation (`REIGN_WSL_DISTRO`, default `ReignServer`; it also names the validation lease lane) and deployment (`-Distro`). Never bypass an occupied validation lease or use active player data for verification.

### Deploy local changes

Use the paired primary physical roots and the machine's reviewed deployment-source authority. Follow `../Reign/docs/agent/testing/UI_AND_DEPLOYMENT.md#reviewed-deployment-source` to prepare/review/promote exact report, source and artifact receipts, retained on E:. Deploy never creates or changes authority. Old worktree scripts are recovery-only. A fresh Linux-only candidate may use the retained qualified verifier; a client rebuild is not required solely for server deployment. Do not bypass a missing/stale checkpoint or delete recovery worktrees.

In the default DwemerDistro layout, update inside the distro with `ddistro_server update reign --branch reign|dev|unstable` (or `install`/`repair`), or activate a validated `reign-linux-artifact-v1` package with `sudo -u dwemer bash /var/www/html/ReignServer/scripts/distro-service.sh activate <package>`. `Deploy-LocalWsl.ps1` and `reignctl` apply only to the alternative dedicated layout; the script accepts only the `ReignServer` distro:

1. Verify that `ReignServer` is separately registered with its own virtual disk; the deployment script selects it by default. Confirm `reignctl`, PostgreSQL, Apache and UTF-8 setup exist.
2. Sync only the reviewed server source into `/var/www/html/ReignServer`, preserving its `.git`, ignored `data/` and ignored `runtime/`. Run `sudo reignctl prepare` inside that distro for pinned dependencies and models.
3. Activate the exact successful `reign-linux-build-v1` artifact without rebuilding or changing source:

```powershell
# Set variables to the actual checkout, selected distro and successful Linux report.
& .\scripts\Deploy-LocalWsl.ps1 -Workspace $reignCheckout -LinuxBuildReport $linuxReport -Distro $distro -SkipClient
```

This command is relative to this server checkout. A combined deploy additionally needs the successful product/all report and the licensed Bannerlord directory. Preserve existing Windows installation records and client files during a server-only deploy.

### Start and maintain the local service

The launcher owns normal distro startup, and DwemerDistro startup (`/etc/start_env`) starts an activated Reign after the other servers. For an authorized command-line service probe, use:

```bash
ddistro_server start-services reign   # dedicated layout: sudo systemctl start postgresql apache2 reignserver
curl --fail http://127.0.0.1:8089/health
curl --fail http://127.0.0.1:5102/health
```

An HTTP 503 before managed startup is not by itself an installation failure. Check actual listeners and fresh logs. On shared or clean-test machines, inventory existing services/ports first and avoid changing another distro's services or forwarding configuration.

### Storage, rollback and acceptance

- `/var/www/html/ReignServer/data` owns private settings/API keys, campaigns, logs and vectors. `/var/www/html/ReignServer/runtime` owns retained executables, models and dependency environments. `runtime/current` is a real directory copied from the selected retained version so Windows can read it through `\\wsl.localhost`; `runtime/current-version` records its retained version ID. Preserve both directories during source updates and uninstall. PostgreSQL's lowercase `reign` database remains in PostgreSQL's normal storage, not inside the checkout.
- Default locale is `C.UTF-8`; both `template1` and `reign` must use UTF-8. The database uses port 5432, Apache exposes 8089, Reign binds loopback 5101 and its worker uses loopback 5102.
- Inspect `ddistro_server rollback-list reign`, then use `ddistro_server rollback reign <retained-version-id>` for an authorized compatible rollback (dedicated layout: `sudo reignctl rollback-list` / `rollback`). Code rollback does not undo database migrations. Preserve retained versions and player data; never restore a database merely to make a binary rollback succeed.
- Use `ddistro_server stop-services reign` / `ddistro_server start-services reign` (dedicated layout: `sudo reignctl stop` / `start`) for lifecycle checks. The owned server and vector worker must stop together. `ddistro_server repair reign --branch <installed-branch>` (dedicated: `sudo reignctl repair-permissions`) repairs inherited campaign access; do not substitute broad world-writable permissions or clear ACLs.
- Verify public health, version agreement, `databaseName: reign`, current schema and the worker's loaded 384-dimensional model after warm-up. Inspect fresh `data/logs/server.log`; server/LLM event logs are also available through `/api/logs` and Distro Debugger. Never print settings or credentials during diagnosis.
- Record exact source commits, artifact/report fingerprints and deployed hashes. A clean-install probe uses a fresh isolated distro and verified artifacts, then restores prior machine state. Report server lifecycle, full installer, launcher UI, paid-provider and in-game/native-renderer coverage separately. No game launch, release or merge is implied by deployment authorization.

## Testing budget and shared test resources

These rules keep one change from blocking every other change on the same machine.

- **Targeted checks while working.** Lint the changed files and run only the tests for the
  code you touched, plus the quick smoke checks. Do not run the full test suite for each
  change on a development machine; the full suite runs in CI on the pull request.
- **Time budget.** No test or build command runs longer than 10 minutes. Wrap long runs in
  `timeout` (for example `timeout 10m <command>`), run them in the background, and stop and
  report if they run over. Never wait on an overrun because someone said to let it finish.
- **No full base-versus-branch comparisons.** If a test fails, rerun only the failing tests
  on the base branch to see whether the failure is new.
- **Own test database.** Use a test database only your run uses, created for the run and
  dropped afterwards. Never test against the live database or the live PostgreSQL port.
- **Shared locks have a lease.** When a shared test lock cannot be avoided, take it only for
  the command that needs it, cap that command with `timeout` (at most 15 minutes), and never
  hold it while idle, reviewing or waiting for something else.
- **Clean up before handing off.** Stop every server, worker or watcher you started, drop
  your test databases, release locks, and say so in the report.
- **Keep the suite small.** Add a test only for a real regression or high-risk behaviour that
  cannot be checked another way. Prefer removing duplicate or implementation-detail tests to
  adding more. Mark slow tests and leave them out of the default run.
