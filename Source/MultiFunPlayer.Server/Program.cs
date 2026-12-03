using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Json;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Capabilities;
using MultiFunPlayer.Infrastructure.Media;
using MultiFunPlayer.Infrastructure.Serial;
using MultiFunPlayer.Infrastructure.Storage;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Server;

public static class ServerProgram
{
    private static readonly JsonSerializerOptions StateJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static void Configure(WebApplicationBuilder builder)
    {
        DeviceAxis.InitializeDefaults();
        var storage = StorageOptions.FromEnvironment();
        builder.Services.AddProblemDetails();
        builder.Services.Configure<JsonOptions>(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
        builder.Services.AddSingleton<HeadlessPlayerEngine>();
        builder.Services.AddSingleton(storage);
        ConfigureKeyPersistence(builder, storage);
        builder.Services.AddSingleton<AuthTokenStore>();
        builder.Services.AddSingleton<ScriptCatalog>();
        builder.Services.AddSingleton<FnosScriptAccess>();
        builder.Services.AddSingleton<IHostedService>(services =>
            services.GetRequiredService<FnosScriptAccess>());
        builder.Services.AddSingleton<RuntimeScriptEvaluator>();
        builder.Services.AddSingleton<RuntimeScriptMatcher>();
        builder.Services.AddSingleton<ResourceDiscoveryService>();
        builder.Services.AddSingleton<IOfsMediaSourceAdapterFactory, OfsMediaSourceAdapterFactory>();
        builder.Services.AddSingleton<INetworkMediaSourceAdapterFactory, NetworkMediaSourceAdapterFactory>();
        builder.Services.AddSingleton<ConfigurationMigrationHostedService>();
        builder.Services.AddSingleton<IHostedService>(services =>
            services.GetRequiredService<ConfigurationMigrationHostedService>());
        builder.Services.AddSingleton<OutputTargetRegistry>();
        builder.Services.AddSingleton<IHostedService>(services =>
            services.GetRequiredService<OutputTargetRegistry>());
        builder.Services.AddSingleton<MediaSourceRegistry>();
        builder.Services.AddSingleton<IHostedService>(services =>
            services.GetRequiredService<MediaSourceRegistry>());
        builder.Services.AddSingleton<RuntimeRoutingRegistry>();
        builder.Services.AddSingleton<IHostedService>(services =>
            services.GetRequiredService<RuntimeRoutingRegistry>());
        builder.Services.AddSingleton<DeviceAxisRegistry>();
        builder.Services.AddSingleton<IHostedService>(services =>
            services.GetRequiredService<DeviceAxisRegistry>());
        builder.Services.AddSingleton<StateBroadcaster>();
        var runtimeLogStore = new RuntimeLogStore(builder.Configuration, storage.LogsRoot);
        builder.Services.AddSingleton(runtimeLogStore);
        builder.Logging.AddProvider(new RuntimeLogProvider(runtimeLogStore));
        builder.Services.AddHostedService<EngineTicker>();
        builder.Services.AddHostedService<RuntimeRouteTicker>();
    }

    private static void ConfigureKeyPersistence(WebApplicationBuilder builder, StorageOptions storage)
    {
        var explicitlyConfigured = Environment.GetEnvironmentVariable("MFP_KEYS_ROOT") is not null
            || Environment.GetEnvironmentVariable("MFP_KEYS_PATH") is not null;
        if (!explicitlyConfigured)
            return;

        try
        {
            Directory.CreateDirectory(storage.KeysRoot);
            builder.Services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(storage.KeysRoot))
                .SetDefaultKeyLifetime(TimeSpan.FromDays(
                    ServerOptions.ResolveDataProtectionKeyLifetimeDays(builder.Configuration)))
                .SetApplicationName("MultiFunPlayer");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static void Map(WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.Use(async (context, next) =>
        {
            if (IsHealthPath(context.Request.Path) || IsPublicAsset(context.Request.Path)
                || IsPairingPath(context.Request.Path))
            {
                await next(context);
                return;
            }

            var auth = context.RequestServices.GetRequiredService<AuthTokenStore>();
            if (!auth.IsConfigured)
            {
                await next(context);
                return;
            }

            var actual = ReadToken(context.Request);
            if (!auth.Validate(actual))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await Results.Problem(statusCode: StatusCodes.Status401Unauthorized,
                    title: "Authentication required", detail: "Provide a valid bearer token.")
                    .ExecuteAsync(context);
                return;
            }

            await next(context);
        });

        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", (HeadlessPlayerEngine engine) =>
            Results.Ok(new { status = "ready", state = engine.State.ToString() }));

        app.MapGet("/api/v1/status", (HeadlessPlayerEngine engine) =>
            Results.Ok(ApiModelMapper.ToStatus(engine.Current)));
        app.MapPost("/api/v1/auth/pair", (PairRequest request, AuthTokenStore auth) =>
        {
            return auth.TryPair(request.PairingToken, request.AuthToken) switch
            {
                PairingResult.Paired => Results.Ok(new { status = "paired" }),
                PairingResult.PairingUnavailable => Problem(StatusCodes.Status503ServiceUnavailable,
                    "Pairing unavailable", "Configure a pairing token and writable configuration root.", "pairing_unavailable"),
                PairingResult.AlreadyConfigured => Problem(StatusCodes.Status409Conflict,
                    "Already configured", "The server already has an authentication token.", "already_configured"),
                PairingResult.InvalidPairingToken => Problem(StatusCodes.Status401Unauthorized,
                    "Invalid pairing token", "The pairing token was not accepted.", "invalid_pairing_token"),
                PairingResult.InvalidAuthToken => Problem(StatusCodes.Status400BadRequest,
                    "Invalid auth token", "The new auth token must be at least 16 characters.", "invalid_auth_token"),
                _ => Problem(StatusCodes.Status400BadRequest, "Pairing failed", "The pairing request was rejected.", "pairing_failed")
            };
        });
        app.MapGet("/api/v1/capabilities", (IConfiguration config) =>
        {
            var hz = ServerOptions.ResolveTickHz(config);
            return Results.Ok(new CapabilitiesResponse("v1", hz,
                ["play", "pause", "stop", "seek", "load", "media.play", "media.pause", "media.seek",
                    "media.speed", "runtime.routes", "runtime.navigate", "runtime.segment-loop.internal", "runtime.segment-loop.observed-http"],
                ["funscript", .. InfrastructureCapabilities.All.Where(capability => capability.Available).Select(capability => capability.Id)],
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MFP_AUTH_TOKEN")), "/hubs/state"));
        });
        app.MapGet("/api/v1/adapters", () => Results.Ok(AdapterCapabilityCatalog.Current));
        app.MapPost("/api/v1/discovery/media-servers", async (MediaServerDiscoveryRequest request,
            ResourceDiscoveryService discovery, CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await discovery.DiscoverMediaServersAsync(request.Kind ?? string.Empty,
                    request.TimeoutMilliseconds, cancellationToken).ConfigureAwait(false));
            }
            catch (ArgumentException exception)
            {
                return Problem(StatusCodes.Status400BadRequest, "Invalid media discovery request",
                    exception.Message, "invalid_discovery_request");
            }
            catch (System.Net.Sockets.SocketException exception)
            {
                return Problem(StatusCodes.Status502BadGateway, "Media discovery failed",
                    exception.Message, "discovery_failed");
            }
        });
        app.MapPost("/api/v1/discovery/buttplug-devices", async (ButtplugDeviceDiscoveryRequest request,
            ResourceDiscoveryService discovery, CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await discovery.DiscoverButtplugDevicesAsync(request.Endpoint ?? string.Empty,
                    request.ScanMilliseconds, cancellationToken).ConfigureAwait(false));
            }
            catch (ArgumentException exception)
            {
                return Problem(StatusCodes.Status400BadRequest, "Invalid Buttplug discovery request",
                    exception.Message, "invalid_discovery_request");
            }
            catch (Exception exception) when (exception is IOException or WebSocketException
                or InvalidOperationException)
            {
                return Problem(StatusCodes.Status502BadGateway, "Buttplug discovery failed",
                    exception.Message, "discovery_failed");
            }
        });
        app.MapGet("/api/v1/settings", (IConfiguration config, StorageOptions storage,
            ScriptCatalog catalog, FnosScriptAccess fnosScriptAccess) =>
        {
            var tickHz = ServerOptions.ResolveTickHz(config);
            var maxClients = ServerOptions.ResolveMaxWebSocketClients(config);
            return Results.Ok(new SettingsResponse(1, tickHz, maxClients, storage.ConfigRoot,
                storage.ScriptsRoot, catalog.Roots.ToArray(), storage.LogsRoot, storage.KeysRoot,
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MFP_AUTH_TOKEN")),
                fnosScriptAccess.Snapshot()));
        });
        app.MapGet("/api/v1/configuration/migration",
            (ConfigurationMigrationHostedService migration) => Results.Ok(migration.Status));
        app.MapGet("/api/v1/output-targets", (OutputTargetRegistry registry) =>
            Results.Ok(registry.List()));
        app.MapPost("/api/v1/output-targets", async (OutputTargetRequest request,
            OutputTargetRegistry registry, CancellationToken cancellationToken) =>
            MapOutputTargetOperation(await registry.CreateAsync(ToDefinition(request.Id, request), cancellationToken)
                .ConfigureAwait(false), created: true));
        app.MapPost("/api/v1/output-targets/test", async (OutputTargetRequest request,
            OutputTargetRegistry registry, CancellationToken cancellationToken) =>
            MapOutputTargetOperation(await registry.TestAsync(ToTestDefinition(request), cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPost("/api/v1/output-targets/{id}/test", async (string id,
            OutputTargetRegistry registry, CancellationToken cancellationToken) =>
            MapOutputTargetOperation(await registry.TestAsync(id, cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPut("/api/v1/output-targets/{id}", async (string id, OutputTargetRequest request,
            OutputTargetRegistry registry, CancellationToken cancellationToken) =>
            MapOutputTargetOperation(await registry.UpdateAsync(id, ToDefinition(id, request), cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapDelete("/api/v1/output-targets/{id}", async (string id,
            OutputTargetRegistry registry, RuntimeRoutingRegistry routing,
            CancellationToken cancellationToken) =>
        {
            var operation = await registry.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            if (operation.Status == OutputTargetOperationStatus.Success)
                await routing.RemoveOutputAsync(id, cancellationToken).ConfigureAwait(false);
            return MapOutputTargetOperation(operation, created: false);
        });
        app.MapPost("/api/v1/output-targets/{id}/connect", async (string id,
            OutputTargetRegistry registry, CancellationToken cancellationToken) =>
            MapOutputTargetOperation(await registry.ConnectAsync(id, cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPost("/api/v1/output-targets/{id}/disconnect", async (string id,
            OutputTargetRegistry registry, CancellationToken cancellationToken) =>
            MapOutputTargetOperation(await registry.DisconnectAsync(id, cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapGet("/api/v1/media-sources", (MediaSourceRegistry registry) =>
            Results.Ok(registry.List()));
        app.MapPost("/api/v1/media-sources", async (MediaSourceRequest request,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.CreateAsync(ToDefinition(request.Id, request), cancellationToken)
                .ConfigureAwait(false), created: true));
        app.MapPost("/api/v1/media-sources/test", async (MediaSourceRequest request,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.TestAsync(ToTestDefinition(request), cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPost("/api/v1/media-sources/{id}/test", async (string id,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.TestAsync(id, cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPut("/api/v1/media-sources/{id}", async (string id, MediaSourceRequest request,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.UpdateAsync(id, ToDefinition(id, request), cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapDelete("/api/v1/media-sources/{id}", async (string id,
            MediaSourceRegistry registry, RuntimeRoutingRegistry routing,
            CancellationToken cancellationToken) =>
        {
            var operation = await registry.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            if (operation.Status == MediaSourceOperationStatus.Success)
                await routing.RemoveSourceAsync(id, cancellationToken).ConfigureAwait(false);
            return MapMediaSourceOperation(operation, created: false);
        });
        app.MapPost("/api/v1/media-sources/{id}/connect", async (string id,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.ConnectAsync(id, cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPost("/api/v1/media-sources/{id}/disconnect", async (string id,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.DisconnectAsync(id, cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPost("/api/v1/media-sources/{id}/play", async (string id,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.PlayAsync(id, cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPost("/api/v1/media-sources/{id}/pause", async (string id,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.PauseAsync(id, cancellationToken)
                .ConfigureAwait(false), created: false));
        app.MapPost("/api/v1/media-sources/{id}/seek", async (string id, SeekRequest request,
            MediaSourceRegistry registry, CancellationToken cancellationToken) =>
        {
            if (!double.IsFinite(request.PositionSeconds) || request.PositionSeconds < 0
                || request.PositionSeconds > TimeSpan.MaxValue.TotalSeconds)
                return Problem(StatusCodes.Status400BadRequest, "Invalid seek position",
                    "positionSeconds must be a finite non-negative number.", "invalid_position");
            return MapMediaSourceOperation(await registry.SeekAsync(id,
                    TimeSpan.FromSeconds(request.PositionSeconds), cancellationToken)
                .ConfigureAwait(false), created: false);
        });
        app.MapPost("/api/v1/media-sources/{id}/speed", async (string id,
            PlaybackSpeedRequest request, MediaSourceRegistry registry,
            CancellationToken cancellationToken) =>
            MapMediaSourceOperation(await registry.SetPlaybackSpeedAsync(id, request.PlaybackSpeed,
                    cancellationToken).ConfigureAwait(false), created: false));
        app.MapGet("/api/v1/runtime/routes", (RuntimeRoutingRegistry registry) =>
            Results.Ok(registry.List()));
        app.MapPut("/api/v1/runtime/routes", async (RuntimeRoutesRequest request,
            RuntimeRoutingRegistry registry, CancellationToken cancellationToken) =>
        {
            var routes = (request.Routes ?? []).Select(route => new RuntimeSourceRouteDefinition(
                route.SourceId ?? string.Empty, route.OutputIds ?? [], route.LoopEnabled,
                route.ScriptId, route.ScriptMatchMode ?? "exact", route.SyncOnScriptResourceChanged, route.DetachedScriptAxes));
            return MapRuntimeRoutingOperation(await registry.SetAsync(routes, cancellationToken)
                .ConfigureAwait(false));
        });
        app.MapPost("/api/v1/runtime/routes/{sourceId}/navigate", async (string sourceId, RouteNavigationRequest request,
            RuntimeRoutingRegistry registry, RuntimeScriptEvaluator evaluator, HeadlessPlayerEngine engine,
            CancellationToken cancellationToken) =>
        {
            if (ToNavigationSelection(request) is not { } selection)
                return Problem(StatusCodes.Status400BadRequest, "Invalid navigation selection",
                    "Supply a supported action and only its required selectors.", "invalid_navigation");
            var operation = await registry.NavigateAsync(sourceId, selection, evaluator, engine, cancellationToken)
                .ConfigureAwait(false);
            return operation.Status switch
            {
                RouteNavigationStatus.Success => Results.Ok(new { sourceId, operation.ScriptId, operation.PositionSeconds }),
                RouteNavigationStatus.Missing => Problem(StatusCodes.Status404NotFound, "Navigation destination missing",
                    operation.Error!, "navigation_not_found"),
                RouteNavigationStatus.Conflict => Problem(StatusCodes.Status409Conflict, "Navigation unavailable",
                    operation.Error!, "navigation_unavailable"),
                _ => Problem(StatusCodes.Status502BadGateway, "Media source rejected navigation",
                    operation.Error!, "navigation_rejected")
            };
        });
        const string segmentLoopPath = "/api/v1/runtime/routes/{sourceId}/segment-loop";
        app.MapGet(segmentLoopPath, async (string sourceId, RuntimeRoutingRegistry registry,
            RuntimeScriptEvaluator evaluator, HeadlessPlayerEngine engine, CancellationToken cancellationToken)
            => MapSegmentLoop(await registry.SegmentAsync(sourceId, null, false, evaluator, engine, cancellationToken)));
        app.MapPut(segmentLoopPath, async (string sourceId, RouteSegmentLoopRequest request, RuntimeRoutingRegistry registry,
            RuntimeScriptEvaluator evaluator, HeadlessPlayerEngine engine, CancellationToken cancellationToken) =>
        {
            var valid = request.CurrentChapter ? request.StartSeconds is null && request.EndSeconds is null
                : request.StartSeconds is { } start && request.EndSeconds is { } end
                    && double.IsFinite(start) && double.IsFinite(end) && start >= 0 && end > start;
            return valid ? MapSegmentLoop(await registry.SegmentAsync(sourceId, request, false, evaluator, engine, cancellationToken))
                : Problem(StatusCodes.Status400BadRequest, "Invalid segment", "Supply an ordered range or currentChapter.", "invalid_segment");
        });
        app.MapDelete(segmentLoopPath, async (string sourceId, RuntimeRoutingRegistry registry,
            RuntimeScriptEvaluator evaluator, HeadlessPlayerEngine engine, CancellationToken cancellationToken)
            => MapSegmentLoop(await registry.SegmentAsync(sourceId, null, true, evaluator, engine, cancellationToken)));
        app.MapGet("/api/v1/devices/serial", (HttpContext context) =>
        {
            var root = Environment.GetEnvironmentVariable("MFP_SERIAL_BY_ID_ROOT");
            var ports = new LinuxSerialPortEnumerator(string.IsNullOrWhiteSpace(root)
                    ? "/dev/serial/by-id"
                    : root)
                .Enumerate(context.RequestAborted)
                .Select(port => new SerialDeviceResponse(port.StableId, port.DevicePath, port.LinkTarget));
            return Results.Ok(ports);
        });
        app.MapGet("/openapi/v1.json", () => Results.Json(OpenApiDocument.Value));
        app.MapGet("/api/v1/axes", (HeadlessPlayerEngine engine) => Results.Ok(engine.Current.Values));
        app.MapGet("/api/v1/device-axes", (DeviceAxisRegistry registry) => Results.Ok(registry.List()));
        app.MapPost("/api/v1/device-axes/pose", (DeviceAxesPoseRequest request, OutputTargetRegistry targets) =>
        {
            var values = request.Axes ?? new Dictionary<string, double>();
            var frame = new OutputFrame(TimeSpan.Zero, values, request.IntervalMilliseconds ?? 50);
            var count = targets.PublishPose(frame, request.TargetId);
            return Results.Ok(new { sent = count });
        });
        app.MapPut("/api/v1/device-axes", async (DeviceAxesRequest request,
            DeviceAxisRegistry registry, CancellationToken cancellationToken) =>
            MapDeviceAxesOperation(await registry.ReplaceAsync(request, cancellationToken)
                .ConfigureAwait(false)));
        app.MapPut("/api/v1/device-axes/{axis}", async (string axis, DeviceAxisRequest request,
            DeviceAxisRegistry registry, CancellationToken cancellationToken) =>
            MapDeviceAxisOperation(await registry.UpsertAsync(axis, request, cancellationToken)
                .ConfigureAwait(false)));
        app.MapDelete("/api/v1/device-axes/{axis}", async (string axis,
            DeviceAxisRegistry registry, CancellationToken cancellationToken) =>
            MapDeviceAxisOperation(await registry.DeleteAsync(axis, cancellationToken)
                .ConfigureAwait(false)));
        app.MapGet("/api/v1/logs", (int? limit, RuntimeLogStore store) =>
        {
            var requested = limit ?? 100;
            if (requested is < 1 or > 1000)
                return Problem(StatusCodes.Status400BadRequest, "Invalid log limit", "limit must be between 1 and 1000.", "invalid_limit");
            return Results.Ok(new RuntimeLogsResponse(store.Read(requested), store.DroppedCount > 0, store.Capacity));
        });
        app.MapGet("/api/v1/logs/file", (RuntimeLogStore store) =>
        {
            var snapshot = store.ReadPersistedSnapshot();
            if (snapshot is null)
                return Results.NotFound();
            return Results.File(snapshot, "application/x-ndjson", "runtime.log");
        });

        app.MapGet("/api/v1/scripts", (string? q, ScriptCatalog catalog) => Results.Ok(catalog.Search(q)));
        app.MapGet("/api/v1/script-folders", (ScriptCatalog catalog) => Results.Ok(catalog.ListFolders()));
        app.MapPost("/api/v1/script-folders", (ScriptFolderRequest request, ScriptCatalog catalog) =>
        {
            if (!catalog.TryCreateFolder(request.FolderPath, out var folder, out var error))
                return Problem(StatusCodes.Status400BadRequest, "Folder create failed",
                    error ?? "The folder could not be created.", "folder_create_failed");
            return Results.Created($"/api/v1/script-folders/{Uri.EscapeDataString(folder!)}", new { folder });
        });
        app.MapDelete("/api/v1/script-folders", (string? path, ScriptCatalog catalog) =>
        {
            if (!catalog.TryDeleteFolder(path, out var error))
                return Problem(StatusCodes.Status400BadRequest, "Folder delete failed",
                    error ?? "The folder could not be deleted.", "folder_delete_failed");
            return Results.NoContent();
        });
        app.MapGet("/api/v1/scripts/{id}", (string id, ScriptCatalog catalog) => ReadScript(id, catalog));
        // Query binding preserves catalog IDs containing path separators.
        app.MapGet("/api/v1/script-content", (string id, ScriptCatalog catalog) => ReadScript(id, catalog));
        app.MapPost("/api/v1/scripts", (ScriptUploadRequest request, ScriptCatalog catalog,
            RuntimeScriptEvaluator evaluator) =>
        {
            if (!catalog.TryWrite(request.Id, request.Content, request.Overwrite,
                    out var descriptor, out var error, out var conflict))
            {
                if (conflict)
                    return Problem(StatusCodes.Status409Conflict, "Script already exists",
                        "Set overwrite=true to replace the existing script.", "script_conflict");
                return Problem(StatusCodes.Status400BadRequest, "Invalid script upload",
                    error ?? "The script upload was rejected.", "invalid_script_upload");
            }

            evaluator.Invalidate(descriptor!.Id);
            return Results.Created($"/api/v1/scripts/{Uri.EscapeDataString(descriptor.Id)}", descriptor);
        });
        app.MapPost("/api/v1/scripts/load", (LoadScriptRequest request, ScriptCatalog catalog,
            HeadlessPlayerEngine engine) =>
        {
            string? name = request.Name;
            string? source = "api";
            string? content = null;
            if (!string.IsNullOrWhiteSpace(request.Id))
            {
                if (!catalog.TryRead(request.Id, out var file, out var failure))
                    return ScriptReadProblem(failure);
                name = file!.Script.Name;
                source = $"catalog/{file.Script.Id}";
                content = file.Content;
            }
            else if (request.Content.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                content = request.Content.GetRawText();
            }
            else if (request.Content.ValueKind == JsonValueKind.String)
            {
                content = request.Content.GetString();
            }

            if (string.IsNullOrWhiteSpace(content))
                return Problem(StatusCodes.Status400BadRequest, "Script content required", "Provide an id or a funscript JSON document.", "content_or_id_required");

            var result = FunscriptReader.Default.FromText(name ?? "api.funscript", source!, content);
            if (!result.IsSuccess)
                return Problem(StatusCodes.Status400BadRequest, "Invalid funscript", "The supplied document could not be parsed.", "invalid_funscript");

            if (result.Resources is { Count: > 0 })
                engine.Load(result.Resources);
            else if (result.Resource is not null)
                engine.Load(result.Resource, request.Axis ?? "default");
            else
                return Problem(StatusCodes.Status400BadRequest, "Empty funscript", "The supplied document contains no actions.", "empty_funscript");

            return Results.Ok(ApiModelMapper.ToStatus(engine.Current));
        });

        app.MapPost("/api/v1/player/play", (HeadlessPlayerEngine engine) => Command(engine, engine.Play));
        app.MapPost("/api/v1/player/pause", (HeadlessPlayerEngine engine) => Command(engine, engine.Pause));
        app.MapPost("/api/v1/player/stop", (HeadlessPlayerEngine engine) => Command(engine, engine.Stop));
        app.MapPost("/api/v1/player/seek", (SeekRequest request, HeadlessPlayerEngine engine) =>
        {
            if (!double.IsFinite(request.PositionSeconds) || request.PositionSeconds < 0)
                return Problem(StatusCodes.Status400BadRequest, "Invalid seek position", "positionSeconds must be a finite non-negative number.", "invalid_position");
            engine.Seek(TimeSpan.FromSeconds(request.PositionSeconds));
            return Results.Ok(ApiModelMapper.ToStatus(engine.Current));
        });

        app.Map("/hubs/state", async context => await HandleWebSocket(context));
        app.UseStaticFiles();
        app.MapFallbackToFile("index.html");
    }

    private static IResult MapSegmentLoop(RouteSegmentLoopResult result) => result.Status switch
    {
        RouteNavigationStatus.Success when result.Phase is not null => Results.Ok(new { active = result.StartSeconds.HasValue,
            result.StartSeconds, result.EndSeconds, result.OwnerSourceId, result.Phase }),
        RouteNavigationStatus.Success => Results.Ok(new { active = result.StartSeconds.HasValue, result.StartSeconds, result.EndSeconds, result.OwnerSourceId }),
        RouteNavigationStatus.Missing => Problem(StatusCodes.Status404NotFound, "Segment unavailable", result.Error!, "segment_not_found"),
        _ => Problem(StatusCodes.Status409Conflict, "Segment unavailable", result.Error!, "segment_unavailable")
    };

    private static IResult ReadScript(string id, ScriptCatalog catalog)
        => catalog.TryRead(id, out var response, out var failure) ? Results.Ok(response) : ScriptReadProblem(failure);

    private static IResult ScriptReadProblem(ScriptReadFailure failure) => failure switch
    {
        ScriptReadFailure.Forbidden => Problem(StatusCodes.Status403Forbidden, "Script is not readable",
            "The service does not have permission to read the requested script.", "script_read_forbidden"),
        ScriptReadFailure.Unreadable => Problem(StatusCodes.Status422UnprocessableEntity, "Script read failed",
            "The requested file could not be read as a supported script.", "script_unreadable"),
        _ => Problem(StatusCodes.Status404NotFound, "Script not found", "The requested script id is not in the catalog.", "script_not_found")
    };

    private static IResult Command(HeadlessPlayerEngine engine, Action action)
    {
        action();
        return Results.Ok(ApiModelMapper.ToStatus(engine.Current));
    }

    private static ScriptNavigationSelection? ToNavigationSelection(RouteNavigationRequest request)
    {
        if (!double.IsFinite(request.OffsetSeconds) || Math.Abs(request.OffsetSeconds) > 86_400)
            return null;
        var action = request.Action?.Trim().ToLowerInvariant();
        if (action != "script-start" && (request.OffsetSeconds != 0 || request.OnlyWhenBefore))
            return null;
        var validName = !string.IsNullOrWhiteSpace(request.Name) && request.Name.Length <= 256 && request.Index is null;
        var validIndex = request.Index is >= 0 && request.Name is null;
        var noSelector = request.Name is null && request.Index is null;
        ScriptNavigationAction? type = action switch
        {
            "bookmark-name" when validName => ScriptNavigationAction.BookmarkName,
            "bookmark-index" when validIndex => ScriptNavigationAction.BookmarkIndex,
            "bookmark-next" when noSelector => ScriptNavigationAction.BookmarkNext,
            "bookmark-previous" when noSelector => ScriptNavigationAction.BookmarkPrevious,
            "chapter-name" when validName => ScriptNavigationAction.ChapterName,
            "chapter-index" when validIndex => ScriptNavigationAction.ChapterIndex,
            "chapter-next" when noSelector => ScriptNavigationAction.ChapterNext,
            "chapter-previous" when noSelector => ScriptNavigationAction.ChapterPrevious,
            "script-start" when noSelector => ScriptNavigationAction.ScriptStart,
            _ => null
        };
        return type is { } value ? new(value, request.Name, request.Index, request.OffsetSeconds, request.OnlyWhenBefore) : null;
    }

    private static OutputTargetDefinition ToDefinition(string? id, OutputTargetRequest request)
        => new(id ?? string.Empty, request.Name ?? string.Empty, request.Protocol ?? string.Empty,
            request.Endpoint ?? string.Empty, request.Enabled, request.AutoConnect,
            request.BaudRate, request.Parity, request.DataBits, request.StopBits,
            request.DtrEnable, request.RtsEnable, request.SourceAxis, request.UpdateRateHz,
            request.DeviceName, request.DeviceIndex, request.ActuatorType, request.ActuatorIndex,
            request.DurationMilliseconds, request.TCodeAxes, request.TCodeOutputPrecision,
            request.SendDirtyValuesOnly, request.OffloadElapsedTime, request.UpdateType);

    private static MediaSourceDefinition ToDefinition(string? id, MediaSourceRequest request)
        => new(id ?? string.Empty, request.Name ?? string.Empty, request.Kind ?? string.Empty,
            request.Endpoint ?? string.Empty, request.Enabled, request.AutoConnect,
            request.DeviceId, request.SecretRef, request.SecretValue);

    private static OutputTargetDefinition ToTestDefinition(OutputTargetRequest request)
        => ToDefinition(string.IsNullOrWhiteSpace(request.Id) ? "connection-test" : request.Id,
            request) with { Name = string.IsNullOrWhiteSpace(request.Name) ? "Connection test" : request.Name };

    private static MediaSourceDefinition ToTestDefinition(MediaSourceRequest request)
        => ToDefinition(string.IsNullOrWhiteSpace(request.Id) ? "connection-test" : request.Id,
            request) with { Name = string.IsNullOrWhiteSpace(request.Name) ? "Connection test" : request.Name };

    private static IResult MapOutputTargetOperation(OutputTargetOperation operation, bool created)
        => operation.Status switch
        {
            OutputTargetOperationStatus.Success when created
                => Results.Created($"/api/v1/output-targets/{Uri.EscapeDataString(operation.Target!.Id)}", operation.Target),
            OutputTargetOperationStatus.Success when operation.Target is null => Results.NoContent(),
            OutputTargetOperationStatus.Success => Results.Ok(operation.Target),
            OutputTargetOperationStatus.Invalid => Problem(StatusCodes.Status400BadRequest,
                "Invalid output target", operation.Error ?? "The output target is invalid.", "invalid_output_target"),
            OutputTargetOperationStatus.NotFound => Problem(StatusCodes.Status404NotFound,
                "Output target not found", operation.Error ?? "The output target does not exist.", "output_target_not_found"),
            OutputTargetOperationStatus.Conflict => Problem(StatusCodes.Status409Conflict,
                "Output target already exists", operation.Error ?? "The output target id is already in use.", "output_target_conflict"),
            OutputTargetOperationStatus.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable,
                "Output target storage unavailable", operation.Error ?? "The output target could not be persisted.", "output_target_unavailable"),
            _ => Problem(StatusCodes.Status502BadGateway,
                "Output target connection failed", operation.Error ?? "The output target could not connect.", "output_target_failed")
        };

    private static IResult MapMediaSourceOperation(MediaSourceOperation operation, bool created)
        => operation.Status switch
        {
            MediaSourceOperationStatus.Success when created
                => Results.Created($"/api/v1/media-sources/{Uri.EscapeDataString(operation.Source!.Id)}", operation.Source),
            MediaSourceOperationStatus.Success when operation.Source is null => Results.NoContent(),
            MediaSourceOperationStatus.Success => Results.Ok(operation.Source),
            MediaSourceOperationStatus.Invalid => Problem(StatusCodes.Status400BadRequest,
                "Invalid media source", operation.Error ?? "The media source is invalid.", "invalid_media_source"),
            MediaSourceOperationStatus.NotFound => Problem(StatusCodes.Status404NotFound,
                "Media source not found", operation.Error ?? "The media source does not exist.", "media_source_not_found"),
            MediaSourceOperationStatus.Conflict => Problem(StatusCodes.Status409Conflict,
                "Media source already exists", operation.Error ?? "The media source id is already in use.", "media_source_conflict"),
            MediaSourceOperationStatus.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable,
                "Media source storage unavailable", operation.Error ?? "The media source could not be persisted.", "media_source_unavailable"),
            _ => Problem(StatusCodes.Status502BadGateway,
                "Media source connection unavailable", operation.Error ?? "The media source adapter is unavailable.", "media_source_failed")
        };

    private static IResult MapRuntimeRoutingOperation(RuntimeRoutingOperation operation)
        => operation.Status switch
        {
            RuntimeRoutingOperationStatus.Success => Results.Ok(operation.Routes),
            RuntimeRoutingOperationStatus.Invalid => Problem(StatusCodes.Status409Conflict,
                "Invalid runtime routing", operation.Error ?? "The runtime routes are invalid.",
                "invalid_runtime_routing"),
            _ => Problem(StatusCodes.Status503ServiceUnavailable,
                "Runtime routing storage unavailable",
                operation.Error ?? "The runtime routes could not be persisted.",
                "runtime_routing_unavailable")
        };

    private static IResult MapDeviceAxisOperation(DeviceAxisOperation operation)
        => operation.Status switch
        {
            DeviceAxisOperationStatus.Success when operation.Axis is null => Results.NoContent(),
            DeviceAxisOperationStatus.Success => Results.Ok(operation.Axis),
            DeviceAxisOperationStatus.Invalid => Problem(StatusCodes.Status400BadRequest,
                "Invalid device axis", operation.Error ?? "The device axis setting is invalid.", "invalid_device_axis"),
            DeviceAxisOperationStatus.NotFound => Problem(StatusCodes.Status404NotFound,
                "Device axis setting not found", operation.Error ?? "The device axis setting does not exist.", "device_axis_not_found"),
            DeviceAxisOperationStatus.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable,
                "Device axis storage unavailable", operation.Error ?? "The device axis setting could not be persisted.", "device_axis_unavailable"),
            _ => Problem(StatusCodes.Status400BadRequest, "Device axis operation failed",
                operation.Error ?? "The device axis operation failed.", "device_axis_failed")
        };

    private static IResult MapDeviceAxesOperation(DeviceAxesOperation operation)
        => operation.Status switch
        {
            DeviceAxisOperationStatus.Success => Results.Ok(operation.Axes),
            DeviceAxisOperationStatus.Invalid => Problem(StatusCodes.Status400BadRequest,
                "Invalid device axes", operation.Error ?? "The device axis settings are invalid.", "invalid_device_axes"),
            DeviceAxisOperationStatus.Unavailable => Problem(StatusCodes.Status503ServiceUnavailable,
                "Device axis storage unavailable", operation.Error ?? "The device axis settings could not be persisted.", "device_axes_unavailable"),
            _ => Problem(StatusCodes.Status400BadRequest, "Device axis operation failed",
                operation.Error ?? "The device axis operation failed.", "device_axes_failed")
        };

    private static async Task HandleWebSocket(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "WebSocket upgrade required").ExecuteAsync(context);
            return;
        }

        var broadcaster = context.RequestServices.GetRequiredService<StateBroadcaster>();
        if (!broadcaster.TrySubscribe(out var subscription) || subscription is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "WebSocket capacity reached").ExecuteAsync(context);
            return;
        }

        using (subscription)
        using (var socket = await context.WebSockets.AcceptWebSocketAsync(ReadAuthProtocol(context.Request)))
        {
            var engine = context.RequestServices.GetRequiredService<HeadlessPlayerEngine>();
            subscription.SetInitial(engine.Current);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var sendTask = SendSnapshots(socket, subscription.Reader, engine.Current, linked.Token);
            var receiveTask = DrainUntilClosed(socket, linked.Token);
            await Task.WhenAny(sendTask, receiveTask);
            linked.Cancel();
            try { await Task.WhenAll(sendTask, receiveTask); }
            catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or IOException) { }
            if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None);
        }
    }

    private static async Task SendSnapshots(WebSocket socket, ChannelReader<EngineSnapshot> reader,
        EngineSnapshot initial, CancellationToken cancellationToken)
    {
        await SendSnapshot(socket, initial, cancellationToken);
        await foreach (var snapshot in reader.ReadAllAsync(cancellationToken))
            await SendSnapshot(socket, snapshot, cancellationToken);
    }

    private static async Task SendSnapshot(WebSocket socket, EngineSnapshot snapshot, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(ApiModelMapper.ToStatus(snapshot), StateJsonOptions);
        await socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken);
    }

    private static async Task DrainUntilClosed(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[512];
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
                break;
        }
    }

    private static bool IsHealthPath(PathString path) => path.StartsWithSegments("/health");
    private static bool IsPairingPath(PathString path)
        => path.Equals("/api/v1/auth/pair", StringComparison.OrdinalIgnoreCase);
    private static bool IsPublicAsset(PathString path)
        => path == "/" || path.StartsWithSegments("/public") || path.StartsWithSegments("/assets")
            || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/manifest.webmanifest", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/icon.svg", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/sw.js", StringComparison.OrdinalIgnoreCase);

    private static string? ReadToken(HttpRequest request)
    {
        if (request.Headers.TryGetValue("X-MFP-Token", out var value))
            return value.FirstOrDefault();
        var authorization = request.Headers.Authorization.FirstOrDefault();
        if (authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
            return authorization[7..].Trim();
        if (!request.HttpContext.WebSockets.IsWebSocketRequest)
            return null;
        var protocol = ReadAuthProtocol(request);
        if (protocol is null)
            return null;

        try
        {
            var encoded = protocol["mfp-auth.".Length..].Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? ReadAuthProtocol(HttpRequest request)
        => request.Headers["Sec-WebSocket-Protocol"].SelectMany(value => value?.Split(',') ?? [])
            .Select(value => value.Trim())
            .FirstOrDefault(value => value.StartsWith("mfp-auth.", StringComparison.Ordinal));

    private static bool CryptographicEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static IResult Problem(int statusCode, string title, string detail, string code)
        => Results.Problem(statusCode: statusCode, title: title, detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code });
}

internal static class OpenApiDocument
{
    public static readonly object Value = new
    {
        openapi = "3.0.3",
        info = new { title = "MultiFunPlayer Server API", version = "1.0.0" },
        paths = new Dictionary<string, object>
        {
            ["/health/live"] = new { get = Operation("Liveness") },
            ["/health/ready"] = new { get = Operation("Readiness") },
            ["/api/v1/status"] = new { get = Operation("Current player status") },
            ["/api/v1/auth/pair"] = new { post = Operation("Initial administrator pairing") },
            ["/api/v1/capabilities"] = new { get = Operation("Server capabilities") },
            ["/api/v1/adapters"] = new { get = Operation("Adapter and integration capabilities") },
            ["/api/v1/discovery/media-servers"] = new { post = Operation("Discover Emby or Jellyfin servers") },
            ["/api/v1/discovery/buttplug-devices"] = new { post = Operation("Scan devices through a Buttplug server") },
            ["/api/v1/settings"] = new { get = Operation("Effective non-secret settings") },
            ["/api/v1/configuration/migration"] = new { get = Operation("Legacy configuration migration status") },
            ["/api/v1/output-targets"] = new
            {
                get = Operation("List output targets", "#/components/schemas/OutputTargetList"),
                post = Operation("Create output target")
            },
            ["/api/v1/output-targets/test"] = new { post = Operation("Test an output target without saving it") },
            ["/api/v1/output-targets/{id}"] = new { put = Operation("Update output target"), delete = Operation("Delete output target") },
            ["/api/v1/output-targets/{id}/test"] = new { post = Operation("Retest a saved output target") },
            ["/api/v1/output-targets/{id}/connect"] = new { post = Operation("Connect output target") },
            ["/api/v1/output-targets/{id}/disconnect"] = new { post = Operation("Disconnect output target") },
            ["/api/v1/media-sources"] = new { get = Operation("List media sources"), post = Operation("Create media source") },
            ["/api/v1/media-sources/test"] = new { post = Operation("Test a media source without saving it") },
            ["/api/v1/media-sources/{id}"] = new { put = Operation("Update media source"), delete = Operation("Delete media source") },
            ["/api/v1/media-sources/{id}/test"] = new { post = Operation("Retest a saved media source") },
            ["/api/v1/media-sources/{id}/connect"] = new { post = Operation("Connect media source") },
            ["/api/v1/media-sources/{id}/disconnect"] = new { post = Operation("Disconnect media source") },
            ["/api/v1/media-sources/{id}/play"] = new { post = Operation("Play remote media source") },
            ["/api/v1/media-sources/{id}/pause"] = new { post = Operation("Pause remote media source") },
            ["/api/v1/media-sources/{id}/seek"] = new { post = Operation("Seek remote media source") },
            ["/api/v1/media-sources/{id}/speed"] = new { post = Operation("Set remote media playback speed") },
            ["/api/v1/runtime/routes"] = new
            {
                get = Operation("List persisted source-to-output runtime routes"),
                put = Operation("Replace persisted source-to-output runtime routes")
            },
            ["/api/v1/devices/serial"] = new { get = Operation("Stable Linux serial devices") },
            ["/api/v1/logs"] = new { get = Operation("Bounded redacted runtime logs") },
            ["/api/v1/logs/file"] = new { get = Operation("Download redacted persisted runtime logs") },
            ["/api/v1/device-axes"] = new { get = Operation("List the fixed device axis settings"), put = Operation("Replace the complete device axis configuration") },
            ["/api/v1/device-axes/{axis}"] = new { put = Operation("Update one fixed device axis setting"), delete = Operation("Reset one fixed device axis setting") },
            ["/api/v1/scripts"] = new { get = Operation("List scripts"), post = Operation("Upload a JSON script") },
            ["/api/v1/script-content"] = new { get = Operation("Read a script by catalog ID") },
            ["/api/v1/scripts/load"] = new { post = Operation("Load a Funscript") },
            ["/api/v1/runtime/routes/{sourceId}/navigate"] = new { post = Operation("Seek a named route by script metadata") },
            ["/api/v1/runtime/routes/{sourceId}/segment-loop"] = new
            {
                get = Operation("Read the runtime route segment"),
                put = Operation("Set a runtime route segment by range or current chapter"),
                delete = Operation("Clear the runtime route segment")
            },
            ["/api/v1/player/play"] = new { post = Operation("Play") },
            ["/api/v1/player/pause"] = new { post = Operation("Pause") },
            ["/api/v1/player/stop"] = new { post = Operation("Stop") },
            ["/api/v1/player/seek"] = new { post = Operation("Seek") },
            ["/api/v1/axes"] = new { get = Operation("Current axes") },
            ["/hubs/state"] = new { get = Operation("WebSocket state stream") }
        },
        components = new
        {
            securitySchemes = new
            {
                bearerAuth = new { type = "http", scheme = "bearer" },
                tokenHeader = new { type = "apiKey", name = "X-MFP-Token", @in = "header" }
            },
            schemas = new Dictionary<string, object>
            {
                ["OutputTargetList"] = new
                {
                    type = "array",
                    items = new Dictionary<string, string>
                    {
                        ["$ref"] = "#/components/schemas/OutputTarget"
                    }
                },
                ["OutputTarget"] = new
                {
                    type = "object",
                    required = new[]
                    {
                        "id", "name", "protocol", "endpoint", "sourceAxis",
                        "updateRateHz", "enabled", "autoConnect", "connected",
                        "sentFrames", "coalescedFrames", "droppedFrames",
                        "failedFrames", "reconnects"
                    },
                    properties = new Dictionary<string, object>
                    {
                        ["id"] = new { type = "string" },
                        ["name"] = new { type = "string" },
                        ["protocol"] = new { type = "string" },
                        ["endpoint"] = new { type = "string" },
                        ["sourceAxis"] = new { type = "string" },
                        ["updateRateHz"] = new { type = "integer", minimum = 1, maximum = 333 },
                        ["enabled"] = new { type = "boolean" },
                        ["autoConnect"] = new { type = "boolean" },
                        ["connected"] = new { type = "boolean" },
                        ["lastError"] = new { type = "string", nullable = true },
                        ["sentFrames"] = new { type = "integer", format = "int64", minimum = 0 },
                        ["coalescedFrames"] = new { type = "integer", format = "int64", minimum = 0 },
                        ["droppedFrames"] = new { type = "integer", format = "int64", minimum = 0 },
                        ["failedFrames"] = new { type = "integer", format = "int64", minimum = 0 },
                        ["reconnects"] = new { type = "integer", format = "int64", minimum = 0 },
                        ["lastSentAtUtc"] = new { type = "string", format = "date-time", nullable = true },
                        ["deviceName"] = new { type = "string", nullable = true },
                        ["deviceIndex"] = new { type = "integer", format = "int32", nullable = true },
                        ["actuatorType"] = new { type = "string" },
                        ["actuatorIndex"] = new { type = "integer", format = "int32" },
                        ["durationMilliseconds"] = new { type = "integer", format = "int32", minimum = 1 }
                    },
                    example = new
                    {
                        id = "studio-bridge",
                        name = "Studio bridge",
                        protocol = "tcp",
                        endpoint = "127.0.0.1:8123",
                        sourceAxis = "L0",
                        updateRateHz = 100,
                        enabled = true,
                        autoConnect = true,
                        connected = true,
                        lastError = (string?)null,
                        sentFrames = 1200L,
                        coalescedFrames = 12L,
                        droppedFrames = 12L,
                        failedFrames = 0L,
                        reconnects = 1L,
                        lastSentAtUtc = "2026-08-08T12:00:00Z",
                        deviceName = (string?)null,
                        deviceIndex = (uint?)null,
                        actuatorType = "Vibrate",
                        actuatorIndex = 0U,
                        durationMilliseconds = 50
                    }
                }
            }
        }
    };

    private static object Operation(string summary, string? responseReference = null)
    {
        object response = responseReference is null
            ? new { description = "Success" }
            : new
            {
                description = "Success",
                content = new Dictionary<string, object>
                {
                    ["application/json"] = new
                    {
                        schema = new Dictionary<string, string> { ["$ref"] = responseReference }
                    }
                }
            };
        return new
        {
            summary,
            responses = new Dictionary<string, object> { ["200"] = response }
        };
    }
}

public partial class Program { }

public static class ProgramEntryPoint
{
    public static void Main(string[] args)
    {
        var outputWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var options = new WebApplicationOptions
        {
            Args = args,
            WebRootPath = Directory.Exists(outputWebRoot) ? outputWebRoot : null,
        };
        var builder = WebApplication.CreateBuilder(options);
        ServerProgram.Configure(builder);
        var app = builder.Build();
        ServerProgram.Map(app);
        app.Run();
    }
}
