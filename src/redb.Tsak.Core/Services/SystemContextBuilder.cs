using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using redb.Route.Abstractions;
using redb.Route.Core;
using redb.Route.Controllers;
using redb.Route.Http;
using redb.Route.Processors;
using redb.Route.Quartz;
using redb.Route.Sql;
using redb.Route.Sql.Connection;
using redb.Tsak.Core.Audit;
using redb.Tsak.Core.Contracts;
using redb.Tsak.Core.Dlq;
using redb.Tsak.Core.Controllers;
using redb.Tsak.Core.Monitoring;
using redb.Tsak.Core.Security;
using redb.Core.Providers;

namespace redb.Tsak.Core.Services;

/// <summary>
/// Builds and starts the <c>_system</c> route context that hosts the REST management API.
/// Pipeline: HTTP listener → header bridge → auth (optional) → controller dispatch.
/// Respects <c>Tsak:Api:Enabled</c> config (default: true).
/// </summary>
public class SystemContextBuilder
{
    public const string SystemContextName = "_system";

    /// <summary>Route id of the auth-exempt echo probe on the API port; it ships stopped.</summary>
    public const string EchoRouteId = "system-echo";

    /// <summary>
    /// Route id of the management API itself. Without it the engine derives an id from the listen URI —
    /// <c>http://0.0.0.0:9090/{**path}?host=…</c> — which reads as noise in the dashboard and cannot travel
    /// as a path segment of the routes API.
    /// </summary>
    public const string ApiRouteId = "system-api";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Loopback client used by the facade <c>/metrics</c> route to proxy the OTel listener.</summary>
    private static readonly HttpClient MetricsClient = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly ITsakContextManager _contextManager;
    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SystemContextBuilder> _logger;

    public SystemContextBuilder(
        ITsakContextManager contextManager,
        IConfiguration configuration,
        IServiceProvider serviceProvider,
        ILogger<SystemContextBuilder> logger)
    {
        _contextManager = contextManager;
        _configuration = configuration;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <summary>
    /// Creates and starts the _system context with the REST API if enabled in config.
    /// Returns the context or null if the API is disabled.
    /// </summary>
    public async Task<IRouteContext?> BuildAndStartAsync(
        ITsakModuleRegistry registry,
        CancellationToken ct = default)
    {
        var enabled = _configuration.GetValue("Tsak:Api:Enabled", true);
        if (!enabled)
        {
            _logger.LogInformation("REST API disabled (Tsak:Api:Enabled=false)");
            return null;
        }

        // Secure by default: bind loopback. Local runs work out of the box; exposing the management
        // plane on 0.0.0.0/an external address is now an explicit choice, not the default.
        var host = _configuration.GetValue("Tsak:Api:Host", "127.0.0.1");
        var port = _configuration.GetValue("Tsak:Api:Port", 9090);
        // A bootstrap key turns authentication on by itself; its length and the reserved id are checked here,
        // before anything listens, so a bad value stops the API context with a message that names the setting.
        var bootstrapKeyRecord = AuthBootstrap.Record(_configuration);
        var authEnabled = AuthBootstrap.AuthEnabled(_configuration);

        // Auth-exempt patterns (config: Tsak:Api:AuthExempt). Default: K8s health probes.
        // Patterns ending in '*' use prefix match; otherwise exact (case-insensitive) match.
        var exemptPatterns = _configuration
            .GetSection("Tsak:Api:AuthExempt")
            .Get<string[]>() ?? new[] { "/api/health/*", "/api/health" };

        // Consolidated port summary so an operator sees EVERY configured port in one startup line, instead
        // of hunting through the API, echo and Prometheus setup separately.
        var echoPathSummary = _configuration.GetValue("Tsak:Api:Echo:Path", "/api/echo");
        var promEnabled = _configuration.GetValue("Tsak:Metrics:Prometheus:Enabled", false);
        var promPort = _configuration.GetValue("Tsak:Metrics:Prometheus:Port", 9464);
        var promSummary = promEnabled
            ? $"/metrics on http://{host}:{port}/metrics (scrapes OTel listener http://localhost:{promPort}/metrics)"
            : "disabled";
        _logger.LogInformation(
            "Tsak ports — management API: http://{Host}:{Port} (auth={Auth}); echo: http://{Host}:{Port}{Echo} "
            + "(AutoStart=false); Prometheus: {Prom}",
            host, port, authEnabled, host, port, echoPathSummary, promSummary);

        if (bootstrapKeyRecord is not null)
        {
            _logger.LogInformation(
                "API authentication is on: bootstrap admin key from {Setting} (id={Id})",
                AuthBootstrap.KeyName, AuthBootstrap.RecordId);
            if (AuthBootstrap.OverridesExplicitDisable(_configuration))
                _logger.LogWarning(
                    "Tsak:Auth:Enabled=false is ignored: {Setting} is set, and a configured key turns authentication on. "
                    + "Remove the key to run the API without authentication.", AuthBootstrap.KeyName);
            if (AuthBootstrap.SecretIsDerived(_configuration))
                _logger.LogInformation(
                    "Tsak:Auth:Secret is not set: the secret of the key hashes is derived from {Setting}. Changing the "
                    + "bootstrap key then also invalidates the keys issued through the API; set Tsak:Auth:Secret to keep them.",
                    AuthBootstrap.KeyName);
        }

        // Loud warning: management plane exposed off-loopback with no auth = full unauthenticated admin.
        var isLoopback = string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "::1", StringComparison.Ordinal);
        if (!isLoopback && !authEnabled)
        {
            _logger.LogWarning(
                "SECURITY: the Tsak management API is bound to a non-loopback address ({Host}:{Port}) with "
                + "authentication DISABLED. Anyone who can reach this port gets full unauthenticated admin "
                + "(stop/remove contexts, upload modules, issue keys, dump config). Set Tsak:Auth:Enabled=true "
                + "or bind Tsak:Api:Host to 127.0.0.1 before exposing this port.",
                host, port);
        }

        // 1. Create the context via context manager
        var context = _contextManager.CreateContext(SystemContextName, _serviceProvider, new Dictionary<string, object?>());
        var routeContext = (RouteContext)context;

        // 2. Add HTTP component so http: URIs resolve
        var httpComponent = _serviceProvider.GetService(typeof(HttpComponent)) as HttpComponent;
        if (httpComponent is null)
        {
            _logger.LogError("HttpComponent not available in DI — cannot start REST API. Register AddRedbRouteHttp() in DI.");
            await _contextManager.RemoveContextAsync(SystemContextName);
            return null;
        }
        routeContext.AddComponent(httpComponent);

        // 3. Register services that controllers need
        RegisterServices(routeContext, registry, authEnabled);

        // 4. Build controller registry
        var controllerRegistry = new ControllerRegistry();
        controllerRegistry.RegisterAssembly(typeof(ContextsController).Assembly);

        // 4a. Let plugins contribute additional controllers and services
        var plugins = _serviceProvider.GetService<IEnumerable<ISystemContextPlugin>>()
                      ?? Enumerable.Empty<ISystemContextPlugin>();
        foreach (var plugin in plugins)
        {
            plugin.ConfigureServices(routeContext, _serviceProvider);
            foreach (var asm in plugin.GetControllerAssemblies())
                controllerRegistry.RegisterAssembly(asm);
        }

        // 5. Build auth processor if enabled
        ApiKeyService? apiKeyService = null;
        if (authEnabled)
        {
            apiKeyService = CreateApiKeyService();
            routeContext.AddService(typeof(ApiKeyService), apiKeyService);
        }

        // 5a. Per-IP brute-force throttle on the ACTUAL authentication surface.
        // Every non-exempt API request carries a key, so key-guessing can be attempted against ANY
        // endpoint — not just /api/auth/*. The previous gate was path-limited AND counted every request
        // (so it could not be applied surface-wide without throttling legitimate authenticated traffic).
        // This throttle instead counts key-auth FAILURES per client IP across the whole surface and locks
        // the IP out after Limit failures within WindowSeconds; a valid key clears the counter, so real
        // clients are never affected. Disabled when Limit <= 0.
        var authThrottleLimit = _configuration.GetValue("Tsak:Api:AuthThrottle:Limit", 10);
        var authThrottleWindowSec = _configuration.GetValue("Tsak:Api:AuthThrottle:WindowSeconds", 60);
        var authThrottleLockoutSec = _configuration.GetValue("Tsak:Api:AuthThrottle:LockoutSeconds", 120);
        // Client address for the throttle. The shared Kestrel host resolves X-Forwarded-For against
        // Tsak:Http:TrustedProxies before any consumer runs, so redbHttp.RemoteAddress already IS the
        // client whenever that list is set, whatever the length of the proxy chain. The older
        // Tsak:Api:AuthThrottle:TrustProxyHeaders flag took the right-most XFF hop itself, which is the
        // client only behind exactly one proxy; it stays honoured as a shim when the host list is empty,
        // with a warning, and is ignored when the host resolves.
        var hostTrustedProxies = _serviceProvider.GetService<IOptions<HttpHostingOptions>>()?.Value.TrustedProxies;
        var hostResolvesProxies = hostTrustedProxies?.IsEnabled == true;
        var legacyTrustProxyFlag = _configuration.GetValue("Tsak:Api:AuthThrottle:TrustProxyHeaders", false);
        var authThrottleTrustProxy = legacyTrustProxyFlag && !hostResolvesProxies;
        if (legacyTrustProxyFlag && hostResolvesProxies)
        {
            _logger.LogInformation(
                "Tsak:Api:AuthThrottle:TrustProxyHeaders is ignored: Tsak:Http:TrustedProxies is set and the host resolves the client address");
        }
        else if (legacyTrustProxyFlag)
        {
            _logger.LogWarning(
                "Tsak:Api:AuthThrottle:TrustProxyHeaders is deprecated and assumes exactly ONE reverse proxy " +
                "(right-most X-Forwarded-For hop). Behind a chain of proxies that hop is the next proxy, not the " +
                "client, and every caller shares one throttle bucket. Set Tsak:Http:TrustedProxies instead");
        }
        FailedAttemptThrottle? authThrottle = null;
        if (authEnabled && authThrottleLimit > 0 && apiKeyService is not null)
        {
            authThrottle = new FailedAttemptThrottle(
                maxAttempts: authThrottleLimit,
                window: TimeSpan.FromSeconds(authThrottleWindowSec),
                lockoutDuration: TimeSpan.FromSeconds(authThrottleLockoutSec));
        }

        // 5b. Role enforcement (Tsak:Auth:EnforceRoles, default true when auth is on).
        // Runs immediately after a successful auth check and only there, so it can never
        // touch technical endpoints: auth-exempt paths (k8s probes under /api/health/*)
        // skip the whole block, and the echo / Prometheus routes have their own pipelines.
        var enforceRoles = _configuration.GetValue("Tsak:Auth:EnforceRoles", true);
        // Fail-closed by default: a key with no roles gets NO access to role-gated endpoints. (Set
        // Tsak:Auth:RolelessKeysAreAdmin=true only to keep pre-RBAC keys working as admin during migration.)
        var rolelessKeysAreAdmin = _configuration.GetValue("Tsak:Auth:RolelessKeysAreAdmin", false);
        RoleAuthorizationProcessor? roleAuthorizer = null;
        if (authEnabled && enforceRoles)
        {
            roleAuthorizer = new RoleAuthorizationProcessor(controllerRegistry, rolelessKeysAreAdmin);
            _logger.LogInformation(
                "Role enforcement enabled (roleless keys treated as admin: {Legacy})", rolelessKeysAreAdmin);
        }
        else if (authEnabled)
        {
            _logger.LogWarning(
                "Role enforcement disabled (Tsak:Auth:EnforceRoles=false) — any valid API key may call any endpoint");
        }

        // 6. Add API route
        var echoPath = _configuration.GetValue("Tsak:Api:Echo:Path", "/api/echo");
        var listenUri = $"http:{host}:{port}/{{**path}}?host={host}&port={port}&inOut=true";
        var actionFilters = _serviceProvider.GetService<IEnumerable<IControllerActionFilter>>()
                            ?? Enumerable.Empty<IControllerActionFilter>();
        var dispatcher = new ControllerDispatcherProcessor(controllerRegistry, routeContext, actionFilters);
        routeContext.AddRoutes(r =>
        {
            r.From(listenUri).RouteId(ApiRouteId).Process(async (exchange, ct) =>
            {
                BridgeHttpHeaders(exchange);

                // Only a STOPPED echo reaches this catch-all: a running one out-ranks it by path specificity.
                // The request used to run into the API key check and answer 401, which read as "the echo
                // needs a key". It needs no key, it needs starting, so say that. The exchange is stopped and
                // falls through: the key check below skips it, and PrepareHttpResponse still writes the body.
                if (RequestPathIs(exchange, echoPath))
                {
                    ApiResponse.ServiceUnavailable(exchange,
                        $"The echo route '{EchoRouteId}' is stopped. It needs no API key, but it ships stopped: start it " +
                        $"from the dashboard (Routes) or with POST /api/contexts/{SystemContextName}/routes/{EchoRouteId}/start.");
                    exchange.Stop();
                }

                if (!exchange.IsStopped && apiKeyService is not null && !IsAuthExempt(exchange, exemptPatterns))
                {
                    // Per-IP brute-force lockout on the whole auth surface. The key here is the
                    // AuthorizeProcessor carries NO required roles, so a stopped exchange means the KEY
                    // was missing/invalid (401) — the brute-force signal — never a role denial (403,
                    // enforced separately below). So only genuine key-auth failures feed the throttle,
                    // and a valid key clears the counter.
                    var clientIp = ExtractClientIp(exchange, authThrottleTrustProxy);
                    if (authThrottle is not null && authThrottle.IsLockedOut(clientIp))
                    {
                        ApiResponse.TooManyRequests(exchange,
                            "Too many failed authentication attempts. Try again later.");
                        exchange.Stop();
                    }
                    else
                    {
                        var authorizer = new AuthorizeProcessor(apiKeyService);
                        await authorizer.Process(exchange, ct);

                        if (authThrottle is not null)
                        {
                            if (exchange.IsStopped) authThrottle.RecordFailure(clientIp); // invalid/missing key
                            else authThrottle.RecordSuccess(clientIp);                    // valid key clears state
                        }
                    }

                    // Role check for the authenticated caller. Unreachable for auth-exempt
                    // technical endpoints — they never enter this block.
                    if (!exchange.IsStopped && roleAuthorizer is not null)
                        await roleAuthorizer.Process(exchange, ct);
                }

                if (!exchange.IsStopped)
                    await dispatcher.Process(exchange, ct);

                PrepareHttpResponse(exchange);
            });
        });

        // 6a. Echo route — auth-exempt liveness/debug probe. Reflects the request back as
        //     JSON ("am I reaching the host, and what did it receive?"). It shares the main
        //     API port: its concrete path (default /api/echo) now out-ranks the catch-all
        //     `{**path}` dispatcher thanks to SharedHttpServerManager's specificity ordering,
        //     so no separate port is needed. Ships with AutoStart(false): it stays stopped
        //     until started by hand from the Routes API / dashboard, and while running its own
        //     Process pipeline (no AuthorizeProcessor) answers it without an API key.
        var echoUri = $"http:{host}:{port}{echoPath}?host={host}&port={port}&inOut=true";
        routeContext.AddRoutes(r =>
        {
            r.From(echoUri)
                .RouteId(EchoRouteId)
                .AutoStart(false)
                .Process((exchange, _) =>
                {
                    var echo = BuildEcho(exchange);
                    exchange.Out ??= exchange.In.Clone();
                    exchange.Out.Body = JsonSerializer.SerializeToUtf8Bytes(echo, JsonOptions);
                    exchange.Out.Headers["Content-Type"] = "application/json";
                    exchange.Out.Headers["status.code"] = 200;
                    exchange.Out.Headers[HttpHeaders.ResponseCode] = 200;
                    return Task.CompletedTask;
                });
        });
        _logger.LogInformation(
            "Echo route 'system-echo' registered on http://{Host}:{Port}{Path} (AutoStart=false, no auth)",
            host, port, echoPath);

        // 6b. Prometheus /metrics — exposes the loopback OTel scrape listener through the
        //     facade's Kestrel server (the Api port). No separate public port and no Windows
        //     URL ACL: the OTel listener is loopback-only, and this route rides Kestrel which
        //     binds sockets directly. Auth-exempt (own pipeline) and out-ranks the catch-all by
        //     path specificity. Mounted only when the Prometheus exporter is enabled.
        if (_configuration.GetValue("Tsak:Metrics:Prometheus:Enabled", false))
        {
            var metricsPort = _configuration.GetValue("Tsak:Metrics:Prometheus:Port", 9464);
            var scrapeUrl = $"http://localhost:{metricsPort}/metrics";
            var metricsUri = $"http:{host}:{port}/metrics?host={host}&port={port}&inOut=true";

            // Optional auth for /metrics. Off by default: /metrics rides the Api port,
            // which now binds loopback by default, and Prometheus scrapers usually don't send a
            // key. Operators who expose the Api port externally can require a valid API key by setting
            // Tsak:Metrics:Prometheus:RequireAuth=true.
            var metricsAuth = _configuration.GetValue("Tsak:Metrics:Prometheus:RequireAuth", false)
                              && apiKeyService is not null
                ? new Security.AuthorizeProcessor(apiKeyService)
                : null;

            routeContext.AddRoutes(r =>
            {
                r.From(metricsUri)
                    .RouteId("system-metrics")
                    .Process(async (exchange, ct) =>
                    {
                        if (metricsAuth is not null)
                        {
                            await metricsAuth.Process(exchange, ct);
                            if (exchange.IsStopped) return; // 401 already written by the authorizer
                        }

                        exchange.Out ??= exchange.In.Clone();
                        try
                        {
                            using var resp = await MetricsClient.GetAsync(scrapeUrl, ct);
                            exchange.Out.Body = await resp.Content.ReadAsByteArrayAsync(ct);
                            // The HTTP consumer reads the response content type from
                            // redbHttp.ResponseContentType (a plain "Content-Type" header is
                            // ignored and it would otherwise default to application/json, which
                            // Prometheus rejects). Pass the OTel exposition content type through
                            // verbatim — it carries the `version=0.0.4` Prometheus needs.
                            exchange.Out.Headers[HttpHeaders.ResponseContentType] =
                                resp.Content.Headers.ContentType?.ToString() ?? "text/plain; version=0.0.4; charset=utf-8";
                            exchange.Out.Headers["status.code"] = (int)resp.StatusCode;
                            exchange.Out.Headers[HttpHeaders.ResponseCode] = (int)resp.StatusCode;
                        }
                        catch (Exception ex)
                        {
                            // OTel listener not up (e.g. loopback bind was skipped) — report 503,
                            // never throw out of the scrape route.
                            exchange.Out.Body = System.Text.Encoding.UTF8.GetBytes($"# metrics unavailable: {ex.Message}\n");
                            exchange.Out.Headers[HttpHeaders.ResponseContentType] = "text/plain; charset=utf-8";
                            exchange.Out.Headers["status.code"] = 503;
                            exchange.Out.Headers[HttpHeaders.ResponseCode] = 503;
                        }
                    });
            });
            _logger.LogInformation(
                "Prometheus metrics exposed via facade http://{Host}:{Port}/metrics (proxying loopback :{MetricsPort}, no auth)",
                host, port, metricsPort);
        }

        // 6c. Admin audit writer route — direct://tsak-audit → INSERT into tsak_audit_log.
        //     Mounted only when a redb provider is configured and audit persistence is enabled;
        //     without a database the RouteAdminAuditService is never attached and the log sink
        //     keeps handling audit events.
        var auditProvider = ConfigureAuditRoute(routeContext);

        // 6d. Retention sweeps as first-class cron routes (Routes API/dashboard + scheduler page),
        //     replacing the bare Quartz jobs. Must be added before Start so the cron consumers wire up.
        ConfigureRetentionRoutes(routeContext, auditProvider);

        // 7. Start
        await context.Start(ct);
        _logger.LogInformation("REST API started on http://{Host}:{Port}", host, port);

        // 7a. Attach the persistent audit sink now that the writer route is live. Attach is a
        //     no-op when no provider is configured.
        if (auditProvider != AuditProvider.None
            && _serviceProvider.GetService<IAdminAuditService>() is RouteAdminAuditService routeAudit)
        {
            routeAudit.Attach(routeContext);
        }

        // 7b. Attach the generic broker alert channel (kafka:/amqp:/… from Tsak:Watchdog:Alerts:Endpoint).
        //     No-op unless enabled; the target component must be registered on this context by the host.
        _serviceProvider.GetService<Monitoring.Alerts.AlertDispatcher>()?.AttachEndpointChannel(routeContext);

        return context;
    }

    /// <summary>
    /// Adds the SQL component, registers the audit data source in the context registry, and
    /// mounts the <c>direct://tsak-audit</c> writer route. Returns the resolved provider, or
    /// <see cref="AuditProvider.None"/> when audit persistence is off or no database is
    /// configured — in which case nothing is mounted.
    /// </summary>
    private AuditProvider ConfigureAuditRoute(RouteContext routeContext)
    {
        if (!_configuration.GetValue("Tsak:Audit:Enabled", true))
            return AuditProvider.None;

        var provider = AuditStorage.ResolveProvider(_configuration);
        if (provider == AuditProvider.None)
            return AuditProvider.None;

        var connStr = AuditStorage.ResolveConnectionString(_configuration, provider);
        if (string.IsNullOrEmpty(connStr))
        {
            _logger.LogWarning(
                "Audit provider '{Provider}' configured but connection string missing — audit stays on the log sink",
                provider);
            return AuditProvider.None;
        }

        try
        {
            routeContext.AddComponent(new SqlComponent());

            // Register the ADO provider factory (idempotent) and publish the data source.
            var invariant = AuditStorage.ProviderInvariantName(provider);
            if (!DbProviderFactories.GetProviderInvariantNames().Contains(invariant))
                DbProviderFactories.RegisterFactory(invariant, AuditStorage.ProviderFactory(provider));

            routeContext.AddToRegistry(AuditStorage.DataSourceName, (ISqlConnectionFactory)new SqlConnectionFactory(
                new SqlConnectionOptions
                {
                    ConnectionString = connStr,
                    ProviderName = invariant,
                    ProviderFactory = AuditStorage.ProviderFactory(provider)
                }));

            routeContext.AddRoutes(new TsakAuditRouteBuilder(provider, Storage.TsakStorageScope.ClusterName(_configuration)));

            _logger.LogInformation("Admin audit writer route mounted on {Endpoint} ({Provider})",
                AuditStorage.AuditEndpoint, provider);
            return provider;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to mount admin audit route — falling back to the log sink");
            return AuditProvider.None;
        }
    }

    /// <summary>
    /// Mounts the retention sweeps as <c>cron://</c> routes on the <c>_system</c> context (replacing the
    /// former bare Quartz jobs) — gated exactly as before: audit needs an active provider + a positive
    /// <c>Tsak:Audit:RetentionDays</c>; DLQ needs to be available + a positive <c>Tsak:Dlq:RetentionDays</c>.
    /// The Cron component is added only when at least one sweep is registered; the shared scheduler
    /// (injected into every Tsak context) is ensured so the cron jobs show on the scheduler page too.
    /// </summary>
    private void ConfigureRetentionRoutes(RouteContext routeContext, AuditProvider auditProvider)
    {
        var config = _serviceProvider.GetService<IConfiguration>();
        var loggerFactory = _serviceProvider.GetService<ILoggerFactory>();

        var audit = _serviceProvider.GetService<AuditQueryService>();
        var auditDays = config?.GetValue("Tsak:Audit:RetentionDays", AuditRetentionRouteBuilder.DefaultRetentionDays)
                        ?? AuditRetentionRouteBuilder.DefaultRetentionDays;
        var auditOn = auditProvider != AuditProvider.None && audit is { IsAvailable: true } && auditDays > 0;

        var dlq = _serviceProvider.GetService<DlqService>();
        var dlqDays = config?.GetValue("Tsak:Dlq:RetentionDays", DlqRetentionRouteBuilder.DefaultRetentionDays)
                      ?? DlqRetentionRouteBuilder.DefaultRetentionDays;
        var dlqOn = dlq is { IsAvailable: true } && dlqDays > 0;

        if (!auditOn && !dlqOn)
            return;

        // The retention sweeps are cron routes of this context: it builds its own scheduler from the Tsak options, as
        // every context does; the dashboard reads the scheduler of each context, this one included.
        routeContext.AddComponent(new CronComponent());
        if (_serviceProvider.GetService<redb.Route.Quartz.QuartzSchedulerOptions>() is { } quartzOptions)
            routeContext.AddService(typeof(redb.Route.Quartz.QuartzSchedulerOptions), quartzOptions);

        if (auditOn)
        {
            routeContext.AddRoutes(new AuditRetentionRouteBuilder(
                audit!, auditDays, loggerFactory?.CreateLogger<AuditRetentionRouteBuilder>()));
            _logger.LogInformation("Audit retention route mounted (cron://{Id}, {Days}d)",
                AuditRetentionRouteBuilder.RouteIdName, auditDays);
        }

        if (dlqOn)
        {
            routeContext.AddRoutes(new DlqRetentionRouteBuilder(
                dlq!, dlqDays, loggerFactory?.CreateLogger<DlqRetentionRouteBuilder>()));
            _logger.LogInformation("DLQ retention route mounted (cron://{Id}, {Days}d)",
                DlqRetentionRouteBuilder.RouteIdName, dlqDays);
        }
    }

    /// <summary>
    /// Bridges redbHttp.* headers to route.* headers expected by ControllerDispatcherProcessor.
    /// </summary>
    internal static void BridgeHttpHeaders(IExchange exchange)
    {
        var headers = exchange.In.Headers;
        if (headers.TryGetValue(HttpHeaders.Path, out var path))
            headers[ControllerDispatcherProcessor.PathHeader] = path;
        if (headers.TryGetValue(HttpHeaders.Method, out var method))
            headers[ControllerDispatcherProcessor.MethodHeader] = method;

        // Bridge query parameters: redbHttp.QueryParam.* → query.*
        const string httpPrefix = "redbHttp.QueryParam.";
        foreach (var key in headers.Keys.Where(k => k.StartsWith(httpPrefix)).ToList())
            headers[$"query.{key[httpPrefix.Length..]}"] = headers[key];
    }

    /// <summary>
    /// Resolves the client IP used to key the per-IP auth throttle. The address is
    /// <c>redbHttp.RemoteAddress</c>: the socket peer, or, when <c>Tsak:Http:TrustedProxies</c> is set, the
    /// client the shared Kestrel host already resolved from <c>X-Forwarded-For</c> against that list
    /// (any chain length, unparseable hop stops the walk, untrusted peer ignored). That resolution is the
    /// supported path; this method then has nothing to parse.
    /// <para>
    /// <paramref name="legacyRightmostHop"/> is the deprecated <c>Tsak:Api:AuthThrottle:TrustProxyHeaders</c>
    /// shim, honoured only while the host list is empty: the <b>right-most</b> hop of <c>X-Forwarded-For</c>
    /// is taken as the client. That hop is the address the nearest proxy appended, so a client cannot
    /// forge it, but it is the client only behind exactly ONE proxy. Behind a chain it is the next proxy
    /// in line, every caller lands in that one bucket, and a valid key from anyone clears the counter for
    /// everyone. Falls back to the peer address, then <c>"unknown"</c> (so a header-less request still
    /// shares one bucket rather than bypassing the throttle).
    /// </para>
    /// </summary>
    internal static string ExtractClientIp(IExchange exchange, bool legacyRightmostHop)
    {
        if (legacyRightmostHop)
        {
            var xff = exchange.In.getHeader("X-Forwarded-For")?.ToString();
            if (!string.IsNullOrWhiteSpace(xff))
            {
                // Deprecated single-proxy model: the right-most entry is what the one trusted proxy appended.
                var parts = xff.Split(',');
                var last = parts[^1].Trim();
                if (last.Length > 0)
                    return last;
            }
        }

        return exchange.In.Headers.TryGetValue(HttpHeaders.RemoteAddress, out var ip)
            ? ip?.ToString() ?? "unknown"
            : "unknown";
    }

    /// <summary>
    /// Checks if the request path is exempt from authentication.
    /// Patterns are read from <c>Tsak:Api:AuthExempt</c> (default: K8s health probes
    /// <c>/api/health/*</c> and <c>/api/health</c>). A trailing <c>*</c> means prefix
    /// match; otherwise exact case-insensitive match.
    /// </summary>
    /// <summary>True when the request path equals <paramref name="path"/>, case-insensitive, a trailing slash ignored.</summary>
    internal static bool RequestPathIs(IExchange exchange, string path)
    {
        var requested = exchange.In.Headers.TryGetValue(HttpHeaders.Path, out var p) ? p?.ToString() : null;
        return requested is not null
            && requested.TrimEnd('/').Equals(path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAuthExempt(IExchange exchange, IReadOnlyList<string> patterns)
    {
        var path = exchange.In.Headers.TryGetValue(HttpHeaders.Path, out var p)
            ? p?.ToString() : null;

        if (path is null || patterns.Count == 0) return false;

        foreach (var raw in patterns)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            if (raw.EndsWith('*'))
            {
                var prefix = raw.AsSpan(0, raw.Length - 1);
                if (path.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (path.Equals(raw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Serializes response body to JSON and maps status.code → redbHttp.ResponseCode
    /// so that the HTTP transport returns proper status codes and JSON content.
    /// </summary>
    internal static void PrepareHttpResponse(IExchange exchange)
    {
        if (exchange.Out is null) return;

        // ControllerDispatcherProcessor.WriteResult overwrites status.code to 204 for null
        // results, even when the controller already set a different code via ApiResponse.
        // Restore the intended status from ControllerErrorResponse if present.
        var body = exchange.Out.Body;
        if (body is ControllerErrorResponse errorResp)
            exchange.Out.Headers["status.code"] = errorResp.StatusCode;

        // Map status.code → redbHttp.ResponseCode for HTTP transport
        if (exchange.Out.Headers.TryGetValue("status.code", out var sc))
            exchange.Out.Headers[HttpHeaders.ResponseCode] = sc;

        // Serialize non-primitive bodies to JSON bytes
        if (body is not null && body is not byte[] && body is not string && body is not Stream)
            exchange.Out.Body = JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
    }

    /// <summary>
    /// Builds the echo payload for the <c>system-echo</c> route: reflects the incoming HTTP
    /// request (method, path, query, content-type, remote address, body) back to the caller
    /// so an operator can confirm the host is reachable and see exactly what it received.
    /// </summary>
    internal static object BuildEcho(IExchange exchange)
    {
        var headers = exchange.In.Headers;
        string? H(string key) => headers.TryGetValue(key, out var v) ? v?.ToString() : null;

        // Parsed query params surface as redbHttp.QueryParam.{name}.
        var query = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in headers)
        {
            if (kv.Key.StartsWith(HttpHeaders.QueryParamPrefix, StringComparison.Ordinal))
                query[kv.Key[HttpHeaders.QueryParamPrefix.Length..]] = kv.Value?.ToString();
        }

        // POST bodies arrive as byte[]; surface them as a string so the echo is readable.
        var body = exchange.In.Body switch
        {
            null => null,
            byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
            string s => s,
            var x => x.ToString()
        };

        return new
        {
            status = "alive",
            method = H(HttpHeaders.Method),
            path = H(HttpHeaders.Path),
            url = H(HttpHeaders.Url),
            queryString = H(HttpHeaders.Query),
            query,
            contentType = H(HttpHeaders.ContentType),
            remoteAddress = H(HttpHeaders.RemoteAddress),
            body,
            receivedAt = DateTimeOffset.UtcNow
        };
    }

    private void RegisterServices(RouteContext context, ITsakModuleRegistry registry, bool authEnabled)
    {
        context.AddService(typeof(ITsakContextManager), _contextManager);
        context.AddService(typeof(ITsakModuleRegistry), registry);
        context.AddService(typeof(IConfiguration), _configuration); // for /api/system/config

        // Optional services — register if available in DI
        TryRegisterService<HealthCheckService>(context);
        TryRegisterService<MetricsService>(context);
        TryRegisterService<LogRingBuffer>(context);
        TryRegisterService<ContextInfoCollector>(context);
        TryRegisterService<RouteWatchdogService>(context);
        TryRegisterService<LifecycleAuditService>(context);
        TryRegisterService<ITsakStateStore>(context);
        TryRegisterService<ITsakCoordinator>(context);
        TryRegisterService<AuditQueryService>(context);
        TryRegisterService<Monitoring.Alerts.AlertDispatcher>(context);
        TryRegisterService<Modules.ModuleUploadService>(context);
        TryRegisterService<Modules.ModuleContextMonitor>(context);
        TryRegisterService<DeployAdvisor>(context);
        TryRegisterService<IClusterDeployAdvisor>(context);
        TryRegisterService<Dlq.DlqService>(context);
    }

    private void TryRegisterService<T>(RouteContext context) where T : class
    {
        var service = _serviceProvider.GetService(typeof(T)) as T;
        if (service is not null)
            context.AddService(typeof(T), service);
    }

    private ApiKeyService CreateApiKeyService()
    {
        var secret = AuthBootstrap.Secret(_configuration)
            ?? throw new InvalidOperationException(
                "Tsak:Auth:Secret must be configured when auth is enabled. Minimum 16 characters. "
                + $"(Or set {AuthBootstrap.KeyName}: the worker then needs no other auth setting.)");

        var store = _serviceProvider.GetService<IApiKeyStore>() ?? new ConfigApiKeyStore(_configuration);
        var userProvider = _serviceProvider.GetService<redb.Core.Providers.IUserProvider>();
        var svc = new ApiKeyService(store, secret, userProvider);

        // Revocation-sensitivity knobs. CacheTtl is the full lifetime; the shorter
        // RevocationCheckInterval bounds how long a key revoked on another node stays accepted here.
        var cacheTtl = _configuration.GetValue("Tsak:Auth:CacheTtlSeconds", 300);
        var revoCheck = _configuration.GetValue("Tsak:Auth:RevocationCheckSeconds", 30);
        svc.CacheTtl = TimeSpan.FromSeconds(cacheTtl <= 0 ? 300 : cacheTtl);
        svc.RevocationCheckInterval = TimeSpan.FromSeconds(revoCheck < 0 ? 30 : revoCheck);
        return svc;
    }
}
