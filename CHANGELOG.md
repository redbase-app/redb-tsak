# Changelog — redb.Tsak

All notable changes to redb.Tsak are documented in this file.  
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.0.0/).  
Versioning follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## Projects

| Project | Description |
|---------|-------------|
| `redb.Tsak.Core` | Kernel: contracts, services, security, cluster, hot-reload, monitoring |
| `redb.Tsak.Core.Pro` | Pro features: redb-backed key store, cluster topology |
| `redb.Tsak.Worker` | Hosted process: DI wiring, Serilog, Quartz, Dockerfile |
| `redb.Tsak.Contracts` | Shared wire DTOs |
| `redb.Tsak.Client` | `ITsakApiClient` / `TsakApiClient` — HTTP client |
| `redb.Tsak.CLI` | `tsak` command-line tool — 30 commands |
| `redb.Tsak.Web` | Blazor Server dashboard — 10 pages |
| `redb.Tsak.Web.Pro` | Pro web extensions |
| `redb.Tsak.Templates` | `dotnet new` template pack — the `tsak-worker` host |

---

> **Note on version history:** redb.Tsak has been running in production since version 1.0.0.
> Versions 1.0.0 – 1.0.3 were not published to NuGet (internal deployments only).
> The first public NuGet release is **1.0.4**.

---

## [Unreleased]

Pending changes live in `changelog/unreleased/` until the release; `pwsh scripts/changelog.ps1 -Preview` shows them.

## [4.8.2] — 2026-12-24

### Security

- **YamlDotNet 18.1.2.** Update the tool. With the update come the YamlDotNet 18.1.1 corrections to writing and reading YAML: a string equal to `null` or `~` and a string with a tab at either end are written in quotes, block scalars with CRLF line ends are read as the YAML specification says, and types that are only read-only dictionaries are written as a mapping. Packages: `redb.Tsak.CLI`.
- **Microsoft dependencies move to the December 2026 servicing line (10.0.16 / 11.0.1).** Microsoft.Extensions.*, the SignalR client and System.Security.Cryptography.Xml / Pkcs are referenced at 10.0.16 (11.0.1 on .NET 11), and Microsoft.Bcl.Cryptography, which SqlClient brings at 10.0.2, is pinned to the patched line (GHSA-jhxf-6qff-p2jg). Nothing to change in your code.

### Added

- **`DB_PORT` in `compose.worker.yml` and `compose.stack.yml`.** In redb mode the worker can use a Postgres of your own on any port: set `DB_HOST` and `DB_PORT` in `.env`. Without `DB_PORT` the port is 5432, as before.
- **CONFIG_GUIDE explains how many connection pools a node opens.** Every `Redb:{name}` entry is built once per context, each with its own pool, and the node's own redb and its journal add one each; the guide says how to keep the sum of `Maximum Pool Size` below the database's `max_connections`.

### Changed

- **Tsak 4.8.2 and its images run on redb 4.8.2 and Route 4.8.2, with their fixes.** A database needs no conversion
  step. Packages: `redb.Tsak.Core`, `redb.Tsak.Worker`.
- **The cluster documentation now describes what the cluster does.** A node runs the packages in its own `modules` folder, so one cluster holds replicas of a role and nodes by role; a route marked `.Cluster(true)` is active on one node and moves when that node dies, `cron:` / `qtimer:` routes fire once on a shared Quartz store, and the module assignment records do not decide where a module runs. See *What runs where* in the README. No behavior changed.
- **The documentation no longer says the lifecycle event feed is stored.** `/api/lifecycle` returns the last 1000 events of the answering node from memory: empty after a restart, one feed per node. The admin-action trail (`/api/audit`) is the journal kept in the database. No behavior changed.

### Fixed

- **The Linux archive starts with its own scripts.** `./scripts/start-stack.sh`, `start-worker.sh` and `start-web.sh` of `redb-tsak-<version>-linux-x64.tar.gz` ended with "Permission denied", and through `bash` with "invalid option name": the files had no execute permission and the scripts had Windows line endings. Both are right in the archive now.
- **A worker no longer stops with 0xC0000409 when `Libs/shared` holds a library the worker ships itself.** Such a copy, for example `SQLitePCLRaw.provider.e_sqlite3` from a shared layer copied by hand, loaded a second native SQLite and ended the process on the SQLite provider. The worker now uses its own copy of such a library and logs it once; when the shared copy is newer, a warning says so. Packages: `redb.Tsak.Core`.
- **A named redb instance that creates its schema when its context starts gives its database connection back afterwards.** Before, each such instance kept one connection open for as long as its context ran, which added up across contexts and nodes. Packages: `redb.Tsak.Core`.
- **In a cluster, the death of one node restarted the modules on the node that took its assignments, although they were running there already.** The context was taken down and created again: an exchange in work got 30 seconds to finish, and the other routes of that context missed their fires for that time (a 5-second schedule lost up to six in a row). A node now takes over the assignment of a module it already runs, in the same version and in a started context, without touching the context; the log says `Module ... already runs on node ...; assignment taken without a restart`. A module that does not run there, runs in another version or sits in a stopped context is brought up as before.
- **A node that was cordoned and uncordoned, or that lost the lock of a `.Cluster(true)` route once, never tried for that route again until its context restarted.** The node took its own stop of the consumer for a stop by the operator. It now goes on trying for the lock: uncordoned, it takes the route back or waits in reserve.
- **A worker or dashboard that could not start looked like a crash of the runtime: exit code 139 in a container after an "Unhandled exception" dump.** For example when its database is not reachable at the start. The process now ends with exit code 1 and one last line on standard error, `[FTL] Tsak worker stopped on an error: ...` (or `Tsak dashboard`), naming the cause. It does not retry the connection: the restart policy of the container does, as before.
- **In a cluster, a context or a route stopped on one node was stopped on every node after their restart.** The stop and the start are now remembered for the node they were done on: a context stopped on one node goes on running on the others and stays stopped on that node over its restart. A `.Cluster(true)` route stopped on the node that holds it moves to another node and is not taken back until it is started there again. Records written before the upgrade keep acting on every node that has not written its own ([UPGRADING](UPGRADING.md#in-a-cluster-the-start--stop-state-of-contexts-and-routes-is-per-node)). A restart the watchdog does itself no longer records the context as started, and removing a context removes the records of its started routes too. Without a cluster nothing changes.
- **The watchdog did not write to the lifecycle feed, although the feed has event types for it and the dashboard has their badges.** A hung exchange is now recorded as `ExchangeHung` (once per hang, with the route, the exchange id and how long it hangs), and a restart the watchdog does itself as `WatchdogAutoRestart`, ahead of the stopped and started events of the context. A suspected exchange is not recorded.
- **Cordoning a node did not move its `.Cluster(true)` routes to another node.** The routes of a module never saw the cordon, so the cordoned node kept the lock and went on running them. A cordoned node now stops such a route and releases its lock, another node takes it over (usually within half a minute with the default heartbeat), and the node competes for the route again once uncordoned.
- **The deployment guide no longer tells you to mount a volume over the application folder.** `DEPLOYMENT.md` advised `-v tsak-data:/app` (and `/app/worker` in the compose example) to keep the SQLite store; such a volume also keeps the application files, so a container started from a newer image went on running the old version. The guide now moves the store to a path of its own (`ConnectionStrings__Sqlite=Data Source=/data/redb.db` with `-v tsak-data:/data`), names the right default path of the stack image (`/app/worker/redb.db`) and says how to leave an existing volume. If you followed the old advice, check `GET /api/system/info` after your last update.
- **A module that failed at its first start no longer leaves an empty context behind.** For a module without a configured context name, the stopped context of the failed attempt stayed listed after a working version was deployed (which got a second context) and after the package was removed. The next version now takes the place of that context, and removing the package removes it.
- **A module that did not come up is shown as Faulted with its error.** `GET /api/modules` and the Modules tab of a node showed such a module as `Loaded` beside a stopped context, and the reason was only in the log. The status of a module whose last start failed changes from `Loaded` to `Faulted`, and a new field `error` carries the text of the failure (for an XML route: package, file and position), until a working version replaces it. A monitor that reads the status of modules now sees `Faulted` for them.
- **A package found at start is opened once and released when replaced.** With a module folder configured relative to the working directory (the default `modules`), the first hot-reload scan opened every package of the start a second time, and after a replacement the copy loaded at start stayed in memory until the restart: one extra module load context per package in `moduleContextsAlive`. Nothing to configure.
- **The Dockerfile of the `tsak-worker` template builds again.** It used the .NET 9 images while the project targets .NET 10, so `docker build` failed. In a project created from the template before, change both image tags in its `Dockerfile` to `10.0`.

## [4.8.1] — 2026-12-09

### Added

- `Tsak:Auth:BootstrapKey` turns API authentication on with one setting: the value (16 characters or more) becomes an
  administrator key with the id `bootstrap`, and the worker computes its hash. Without `Tsak:Auth:Secret` the secret is
  derived from that key, so changing the key also invalidates keys issued through the API; see "The first API key" in
  `DEPLOYMENT.md`. A standalone dashboard without `Tsak:Web:Nodes` presents the same setting to the worker at
  `Tsak:Web:StandaloneUrl`, so in the stack image the one variable is enough for both.
- **Metrics of all cluster nodes in one place.** Each cluster node writes its latest metrics snapshot to the redb store every `Tsak:Metrics:ClusterReportIntervalSeconds` (60 by default, `0` turns it off): one record per node, no history. Read them with `GET /api/cluster/metrics`, `tsak cluster metrics` (`TsakApiClient.GetClusterMetricsAsync`) or on the Cluster page of the dashboard in cluster mode. Nothing to do on upgrade; a node of an older version writes no record and is absent from the list.
- **Docker Compose layouts ship in `deploy/docker`.** Worker alone, web panel alone, worker with panel and Postgres, and the one-container stack, each with its `.env` example: copy the example to `.env` and run `docker compose -f <file> up -d`. As in the images the management API then answers without a key; set `TSAK_API_KEY` (16 characters or more) before the port is reachable from outside, and it becomes the worker's administrator key (`Tsak:Auth:BootstrapKey`) and the key the panel presents.
- **`dataSource=redb` and `dataSource=redb:<name>` work in Tsak packages.** Every context now has the `sql:` data source `redb`: the statement runs on the connection of the worker's redb service, or of a named instance from the context's `Redb` section, and inside a transacted block commits or rolls back with the block's redb steps. Nothing to configure; a name no instance carries is refused when the context starts the endpoint.

### Fixed

- **The documented shutdown key `Tsak:Shutdown:TimeoutSeconds` had no effect; the drain window is `RedbRoute:ShutdownTimeout`.** The README and the Kubernetes manifest in `deploy/k8s` named a key no code reads. Set `RedbRoute__ShutdownTimeout` (default `00:00:30`, one window per context, the contexts one after another) and size `terminationGracePeriodSeconds` as the README's "Graceful termination" section describes.
- **The redb.Tsak.Core package README said the loader wraps `RouteBuilder` subclasses as modules; it does not.** A module is a type implementing `ITsakModule` or a static `InitRoute.main`; register a `RouteBuilder` from `main` with `ctx.AddRoutes(...)`.
- **A named redb instance (`Redb` section of a context) with `EnsureCreated` kept working on a database whose schema is newer than the build serves.** The refusal (`RedbSchemaNewerException`) was logged as a warning and the instance was registered anyway. It is now not registered: the log has an error with the text of the refusal, and a module asking for the instance gets "not found". Other failures of the schema bootstrap stay a warning, as before. The cluster dashboard no longer waits out `RedbSchemaNewerException` while it waits for the worker to create the schema. Use a Tsak version that matches the database.
- **A named redb instance (`Redb` section of a context) whose schema bootstrap failed at start was visible only as one warning in the log.** The `redb` health check is now Degraded for it and names the context, the instance and the kind of the failure (`not initialized`); the text of the failure is in the node log; the instance is registered as before. When the schema lock is not released in time (`RedbSchemaLockTimeoutException`, another process is still upgrading the database), the instance is not registered: the log has an error and the health check says `not registered`. Restart the worker once the other process has finished.
- **The worker's startup line `Database: provider=..., tier=...` named the wrong tier when `Tsak:Redb:UsePro` was not set.** The worker registers the Pro provider by default, and the line reported a different tier. The line now names the tier that is registered. Nothing to do; only the log text changes.
- **The dashboard's startup line named `Tsak:Web:StandaloneUrl` (or `http://localhost:9090`) as the worker it calls even when `Tsak:Web:Nodes` was set.** The line now names the nodes the dashboard really calls. Nothing to do; only the log text changes.
- **The dashboard in cluster mode registered the Free provider when `Tsak:Redb:UsePro` was not set, while the worker registers Pro.** Both now read the key with the same default (`true`). Nothing to do if the key is set; a dashboard that must stay on the Free provider sets `Tsak:Redb:UsePro=false`.
- **The standalone dashboard showed every configured node as Online without calling it.** A node's status now comes from its `GET /api/health/live`: a node that does not answer is shown as offline with the reason, and its last heartbeat is the time of its last answer. The call waits at most `Tsak:Web:NodeProbe:TimeoutSeconds` (2) and its answer is kept for `Tsak:Web:NodeProbe:CacheSeconds` (5). The worker's `/api/health/live` must be reachable from the dashboard without a key, which is the default.
- **`compose.worker.yml` with its `.env` example did not start, and `compose.stack.yml` in redb mode left Postgres unused.** The worker restarted in a loop looking for a Postgres server the in-memory mode never starts; the stack kept its data in a SQLite file inside the container while Postgres ran next to it. In both files the mode is now one line of `.env`: `COMPOSE_PROFILES=standalone` (the example's value; in-memory storage, no database server) or `COMPOSE_PROFILES=redb` (Postgres, started next to it and waited for). If your `.env` comes from an earlier example, add that line or pass `--profile standalone` / `--profile redb`: without either, `up -d` answers "no service selected". If you ran `compose.stack.yml` "in redb mode" before, its data was in that SQLite file and does not move to Postgres by itself: after the update the stack starts on Postgres with an empty state. `TSAK_STORAGE_TYPE` is no longer read; `DB_HOST` still is. On Postgres (also in `compose.full.yml`) the scheduler now runs in clustered mode, so a second worker can share the database. `compose.web.yml` reaches a worker published on the same host on Docker Engine for Linux too: its default `WORKER_ENDPOINT` host, `host.docker.internal`, existed on Docker Desktop only.

## [4.8.0] — 2026-12-01

### Breaking

- **`ITsakApiClient` has a new member, `GetLogsBeforeAsync`.** A class of your own that implements the interface (a
  test double, a wrapper) adds it; code that only calls the client is not affected. Packages: `redb.Tsak.Client`. Upgrade: [UPGRADING.md](UPGRADING.md#itsakapiclient-has-getlogsbeforeasync).
- **Tsak no longer has licence code.** `ITsakLicenseManager`, `TsakLicenseManager`, `TsakLicenseNodeLimitException`,
  `LicenseConfigReader` and `ClusterOptions.LicenseCheckIntervalIterations` are removed, and `ClusterCoordinator` and
  `RedbNodeRegistry` lose their licence parameter. A cluster has no node limit; a `License` setting is ignored. Packages: `redb.Tsak.Core`, `redb.Tsak.Core.Pro`, `redb.Tsak.Web.Pro`. Upgrade: [UPGRADING.md](UPGRADING.md#no-licence-code-any-more).
- **An `Errored` route makes the node not ready.** A route whose consumer failed to start (a broker not up yet) used to
  leave `/api/health/ready` at `200`; the new `routes` check is now Unhealthy and names the route until the start retry
  starts it, so readiness answers `503`. Liveness is unchanged. Packages: `redb.Tsak.Core`. Upgrade: [UPGRADING.md](UPGRADING.md#an-errored-route-makes-the-node-not-ready).
- **The redb.Tsak libraries target .NET 10 and .NET 11; .NET 8 and .NET 9 are no longer targets.** Both reached end of
  support on 10 November 2026. A host or module on .NET 8 or 9 stays on 4.7.x or moves to .NET 10. The worker and the
  dashboard stay .NET 10 applications. Upgrade: [UPGRADING.md](UPGRADING.md#net-10-and-net-11-only).

### Added

- **`GET /api/logs?beforeId=` pages the node's log buffer backwards.** It returns the entries older than the given id,
  newest first (200 by default), for a "load older" view; `TsakApiClient.GetLogsBeforeAsync` calls it. `afterId` and
  `beforeId` cannot be combined. Packages: `redb.Tsak.Core`, `redb.Tsak.Client`.
- **The worker's `RedbRoute` section applies to every module context**: the consumer start retry, thread pool profiles,
  attachment limits and the other route engine options. Before, Tsak ignored the section and ran each context on the
  defaults. The REST API's own context keeps the defaults. Packages: `redb.Tsak.Core`.
- **A node switcher in the dashboard's top bar.** On a cluster the chip shows the node of the page; its list shows every
  node with its state (up or down and since when, leader, cordoned, version) and opens the same page, sub-page and
  address query on the chosen node. Keys: `n` opens it, `[` and `]` go to the previous and next node of the group. A
  page of a node that is down says so above its content; a route that is not on the chosen node says that too. Packages: `redb.Tsak.Web`.

### Changed

- **Tsak 4.8.0 and its images run on redb 4.8.0 and redb.Route 4.8.0.** The worker's store takes the redb 4.8.0 database
  upgrade at its first start; all nodes of one cluster database move to 4.8.0 together, as the redb 4.8.0 upgrade notes
  describe. Packages: `redb.Tsak.Core`, `redb.Tsak.Worker`.
- **The dashboard keeps a page's filters in its address.** The time range of a node page, the status filter of Routes,
  the type of Endpoints, the search of Dead-letter and Audit, and the tab, level and search of Logs now survive a reload,
  a shared link and a change of node. Packages: `redb.Tsak.Web`.
- **The dashboard's log page keeps what it has read of each node while the browser tab is open.** Coming back to a
  node shows its lines at once and reads only the new ones; lines the node dropped meanwhile show as "N lines skipped",
  a restart of the node starts the view anew, "load older" pages back through the node's buffer, and long views scroll
  without slowing down. The filter works on the lines already read. Packages: `redb.Tsak.Web`.
- **Microsoft dependencies move to the 10.0.15 servicing line.** Microsoft.Extensions.*, Microsoft.Data.Sqlite, System.Security.Cryptography.Xml / Pkcs and the ASP.NET Core packages are referenced at 10.0.15 (was 10.0.13). An
  application that pins one of them lower raises its pin.
- **The worker and stack images check liveness instead of a running process.** Their Docker `HEALTHCHECK` now calls
  `GET /api/health/live` on the management API, so a hung worker shows as unhealthy; a route that failed to start does
  not. A deployment that overrides `HEALTHCHECK` sees no change; one with `Tsak:Api:Enabled=false` or the API bound to one
  non-loopback address overrides it (DEPLOYMENT.md, "Container health").

### Fixed

- **Stored dead-letter bodies and attachments and base64 module signatures read the same on .NET 10 and .NET 11.** A
  base64 value whose last character has non-zero unused bits, refused by .NET 11, is decoded as .NET 10 decodes it.

## Earlier versions

Earlier releases are archived by line in [changelog/](changelog/): [4.7.x](changelog/CHANGELOG-4.7.x.md), [4.6.x](changelog/CHANGELOG-4.6.x.md), [4.5.x](changelog/CHANGELOG-4.5.x.md), [4.4.x](changelog/CHANGELOG-4.4.x.md), [4.3.x](changelog/CHANGELOG-4.3.x.md), [4.2.x](changelog/CHANGELOG-4.2.x.md), [4.1.x](changelog/CHANGELOG-4.1.x.md), [4.0.x](changelog/CHANGELOG-4.0.x.md), [3.x](changelog/CHANGELOG-3.x.md), [2.x](changelog/CHANGELOG-2.x.md), [1.x](changelog/CHANGELOG-1.x.md).
The worker's development log of March 2026, before the versioned releases, is
[changelog/worker-devlog-2026-03.md](changelog/worker-devlog-2026-03.md).
