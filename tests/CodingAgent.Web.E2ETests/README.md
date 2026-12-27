# CodingAgent.Web.E2ETests

End-to-end tests for the Coding Agent pipeline using Playwright against the Blazor app, Pipeline API and
Scheduler hosted in-process on real Kestrel ports.

## Architecture

The harness runs the deployed topology inside the test process. `E2EFixture` starts the Pipeline API
(`ApiE2EWebApplicationFactory`), the Scheduler (`SchedulerE2EWebApplicationFactory`) and the Blazor app
(`E2EWebApplicationFactory`, the only monolith factory) on real Kestrel ports. `FakeJobController` stands
in for dispatch, and `JobControllerE2EWebApplicationFactory` hosts the real Job Controller for
reconciliation tests. External dependencies, including the Kubernetes Job API, are in-memory fakes. Most
test classes share the fixture through `E2ECollection`, and every test resets it first. Multi-replica
tests use `MultiReplicaE2ECollection`, the real settings handler tests use `RealSettingsE2ECollection`,
and the System tier (`Infrastructure/SystemTier/`, trait `Category=System`) runs the Pipeline API
against real Postgres and Redis containers through Testcontainers; it needs Docker and is skipped
without it.

## Running tests

The full suite takes about 15 minutes. While you work on tests, run only the class you change and
let CI run the full suite.

### Without Docker (agent pods, Linux and Windows dev machines)

`dotnet test` on this project is a silent no-op: the csproj keeps `IsTestProject=false` so the
solution-wide unit test run skips it. Build with the property set, then run the DLL with
`dotnet vstest`:

```bash
dotnet build tests/CodingAgent.Web.E2ETests/ -c Debug -p:IsTestProject=true
dotnet vstest tests/CodingAgent.Web.E2ETests/bin/Debug/net11.0/CodingAgent.Web.E2ETests.dll --TestCaseFilter:"FullyQualifiedName~RunsListTests" --Blame:"CollectHangDump;HangDumpType=None;TestTimeout=5m"
```

- Classes that derive from `HeadlessE2ETestBase` need no browser.
- Classes that derive from `E2ETestBase` drive Chromium through Playwright. They need the browser
  that matches the repository's `Microsoft.Playwright` and Chromium's system libraries. The agent
  images include neither. In an agent pod (non-root, no sudo), install both after the build, then
  run the test with the `user-apt` environment loaded:

  ```bash
  PW=tests/CodingAgent.Web.E2ETests/bin/Debug/net11.0/.playwright
  $PW/node/linux-*/node $PW/package/cli.js install --only-shell chromium
  user-apt install libasound2t64 libatk1.0-0t64 libatk-bridge2.0-0t64 libatspi2.0-0t64 libdbus-1-3 libgbm1 libxcomposite1 libxdamage1 libxfixes3 libxkbcommon0 libxrandr2
  . ~/.user-apt/env && dotnet vstest tests/CodingAgent.Web.E2ETests/bin/Debug/net11.0/CodingAgent.Web.E2ETests.dll --TestCaseFilter:"FullyQualifiedName~SettingsCrudTests" --Blame:"CollectHangDump;HangDumpType=None;TestTimeout=5m"
  ```

  This downloads about 150 MB, so do it only when you work on a Playwright class. `user-apt`
  skips packages that are already installed (see `docs/configuration.md`). A test that fails
  with `error while loading shared libraries: <name>.so` ran without the libraries: load
  `~/.user-apt/env` in the same shell command as `dotnet vstest`.
- On a Linux dev machine, install the system libraries (needs root) and the browser that matches
  the repository's `Microsoft.Playwright` (as your own user) once:

  ```bash
  PW=tests/CodingAgent.Web.E2ETests/bin/Debug/net11.0/.playwright
  sudo $PW/node/linux-*/node $PW/package/cli.js install-deps chromium
  $PW/node/linux-*/node $PW/package/cli.js install --only-shell chromium
  ```

  On Windows, run `pwsh tests/CodingAgent.Web.E2ETests/bin/Debug/net11.0/playwright.ps1 install chromium`.
- In an agent pod, do not run the whole suite. It is long and memory-heavy. Run the classes you
  changed, and let the pipeline's CI round run the rest.
- The `--Blame` option aborts a test that makes no progress for 5 minutes and prints its name
  ("The test running when the crash occurred: ..."). CI uses the same setting.

### With Docker

```bash
# Build the E2E test image (first time or after code changes)
docker build -f dockerfiles/e2e-tests.Dockerfile -t e2e-tests .

# Run E2E tests
docker run --rm --ipc=host e2e-tests
```

The `--ipc=host` flag is required for Chromium shared-memory stability.

## CI

The workflow (`.github/workflows/e2e-tests.yml`) runs on `push` to `main` and on all pull requests.
It splits the suite across three matrix jobs, `e2e (shard N/3)`: the sorted list of E2E test
methods is dealt round-robin, so each shard runs about a third of the browser and the headless
tests. A gate job named `e2e` passes only when every shard passes. A separate job, `e2e-system`,
runs the System tier (`Category=System`) directly on the runner with Docker and
`E2E_REQUIRE_DOCKER=true`, so a missing Docker fails instead of skipping; it fails when it discovers
no System tests, has `timeout-minutes: 20`, and is not part of the `e2e` gate. To find a failed
test, open the failed shard's log; the `e2e` job only reports that a shard failed. The log also shows how long each
test took.

Each shard job has `timeout-minutes: 30`. GitHub reports a job that hits this limit as cancelled,
not failed, and its log ends without a test summary. The 5-minute hang timeout fails the run first
and names the hung test.

## Navigating in browser tests

Cockpit pages run as Blazor WebAssembly and are not prerendered. Until the client has started and
rendered the page, there is nothing to click, and its first renders show "Loading…" placeholders.
Load every cockpit page with `Page.GotoCockpitPageAsync(url)` and reload it with
`Page.ReloadCockpitPageAsync()` (`Infrastructure/BlazorPageExtensions.cs`). Both return when
CockpitLayout's theme toggle has its Blazor event handler, no `.auth-authorizing` or
`.cockpit-empty` "Loading…" placeholder is left, and the page has settled (no request open, DOM
quiet). Otherwise they throw a `TimeoutException` that names the URL and the missing condition.
Before you use a control outside the layout that renders later (a drawer, a dialog, a form after
its data loads), wait for its handler with
`WaitForInteractiveAsync(selector)`.
`LayerBoundaryTests.E2E_BrowserNavigations_UseCockpitReadyHelpers` in
`tests/CodingAgent.Pipeline.UnitTests` fails when `PageObjects/` or `Tests/` call `GotoAsync`
or `ReloadAsync` directly. The only exceptions are `Page.GotoAsync("about:blank")` and
`AccessControlTests.cs`.

## Waiting in browser tests

Do not sleep for a fixed time. Wait for the condition you need with `Assertions.Expect(...)` or `WaitForSelectorAsync`.
Before you read the page only once (a row count, a text, the absence of something), call `Page.WaitForSettledAsync()`:
it returns when no request is open and the DOM has stopped changing. It does not see what the server still has to
push (hub events, a timed refresh), so wait for that condition itself.
`LayerBoundaryTests.E2E_BrowserTests_DoNotSleepForAFixedTime` fails when `PageObjects/` or `Tests/` call
`WaitForTimeoutAsync`.

In headless tests, `Fixture.JobController.WaitForFullPassAsync()` proves that the fake job controller had another chance to
hand out a job, for assertions like "this agent gets no job".

## Infrastructure

| File | Purpose |
|------|---------|
| `E2EWebApplicationFactory.cs` | Blazor app host on a real Kestrel port, with in-memory fakes; the only monolith factory |
| `ApiE2EWebApplicationFactory.cs` | Pipeline API host (agent hub, `/api/work-items/*`) on a real Kestrel port |
| `JobControllerE2EWebApplicationFactory.cs` | Real Job Controller (ReconciliationLoop) against the E2E API host |
| `E2ETestBase.cs` | Base class for browser (Playwright) tests |
| `HeadlessE2ETestBase.cs` | Base class for state-only tests; needs no browser |
| `MultiReplicaTestBase.cs` | Base class for multi-replica tests |
| `E2EFixture.cs` | xUnit collection fixture: starts the API, Scheduler, Blazor and Job Controller hosts once per run; starts the shared browser on first use |
| `E2ECollection.cs` | Shares one E2EFixture across most test classes; the multi-replica, real settings and System tier classes have their own collections |
| `MultiReplicaE2EFixture.cs` | Two API hosts sharing a fake Redis store |
| `RealSettingsE2EFixture.cs` | E2E hosts without the settings shim, so settings routes reach the real API handlers |
| `SystemTier/` | System tier: Testcontainers Postgres and Redis (`SystemContainers`), `SystemApiFactory`, `SystemE2ETestBase`, `RequiresDockerFact` |
| `SchedulerE2EWebApplicationFactory.cs` | Scheduler host on a real Kestrel port, started for every test run; leader election removed so `PipelineLoopService` runs |
| `RealAgentWorkerHarness.cs` | Real agent worker built in-process against the E2E API host |
| `FakeAgentClient.cs` | In-process fake agent for tests that don't need a real agent pod |
| `FakeJobController.cs` | Stubs K8s Job dispatch for in-process tests |
