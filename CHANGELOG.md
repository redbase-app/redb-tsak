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
