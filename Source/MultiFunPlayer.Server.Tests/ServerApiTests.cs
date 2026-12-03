using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Media;
using MultiFunPlayer.Infrastructure.Output;
using MultiFunPlayer.Infrastructure.Storage;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Server.Tests;

[Collection("Server environment")]
public sealed class ServerApiTests : IClassFixture<WebApplicationFactory<MultiFunPlayer.Server.Program>>
{
    private readonly WebApplicationFactory<MultiFunPlayer.Server.Program> _factory;

    public ServerApiTests(WebApplicationFactory<MultiFunPlayer.Server.Program> factory)
    {
        _factory = factory;
        Environment.SetEnvironmentVariable("MFP_AUTH_TOKEN", null);
    }

    [Fact]
    public async Task Health_is_anonymous_and_ready()
    {
        using var client = _factory.CreateClient();
        var live = await client.GetAsync("/health/live");
        var ready = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }

    [Fact]
    public async Task Status_and_capabilities_are_available()
    {
        using var client = _factory.CreateClient();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/status");
        var capabilities = await client.GetFromJsonAsync<JsonElement>("/api/v1/capabilities");

        Assert.Equal("empty", status.GetProperty("state").GetString(), ignoreCase: true);
        Assert.Equal("v1", capabilities.GetProperty("apiVersion").GetString());
        Assert.InRange(capabilities.GetProperty("tickHz").GetInt32(), 1, PlaybackRates.MaximumHz);
        Assert.Contains("media.play", capabilities.GetProperty("commands").EnumerateArray()
            .Select(command => command.GetString()));
        Assert.Contains("media.speed", capabilities.GetProperty("commands").EnumerateArray()
            .Select(command => command.GetString()));
        Assert.Contains("runtime.routes", capabilities.GetProperty("commands").EnumerateArray()
            .Select(command => command.GetString()));
    }

    [Fact]
    public async Task Adapter_capabilities_are_versioned_and_do_not_claim_unwired_crud()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/v1/adapters");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("v1", payload.GetProperty("apiVersion").GetString());
        Assert.Equal("1.0", payload.GetProperty("schemaVersion").GetString());
        var transports = payload.GetProperty("transports").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, StringComparer.OrdinalIgnoreCase);
        foreach (var id in new[] { "tcp", "udp", "websocket", "serial", "file", "the-handy", "buttplug" })
        {
            Assert.True(transports.ContainsKey(id));
            Assert.Equal("direct", transports[id].GetProperty("integration").GetString());
        }
        Assert.Contains(transports.Keys, id => id.Equals("ofs-websocket", StringComparison.OrdinalIgnoreCase));

        var adapters = payload.GetProperty("adapters").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetString()!, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("ready", adapters["output.tcp"].GetProperty("implementationStatus").GetString());
        Assert.Equal("direct", adapters["output.buttplug"].GetProperty("integration").GetString());
        Assert.Equal("ready", adapters["output.buttplug"].GetProperty("implementationStatus").GetString());
        Assert.Equal("ready", adapters["output.the-handy"].GetProperty("implementationStatus").GetString());
        Assert.Equal("unsupported", adapters["output.pipe"].GetProperty("implementationStatus").GetString());
        Assert.Equal("blocked", adapters["media.mpv"].GetProperty("implementationStatus").GetString());
        Assert.Equal("ready", adapters["media.emby"].GetProperty("implementationStatus").GetString());
        Assert.Equal("ready", adapters["media.jellyfin"].GetProperty("implementationStatus").GetString());
        Assert.Equal("ready", adapters["media.plex"].GetProperty("implementationStatus").GetString());
        Assert.Equal("ready", adapters["media.vlc"].GetProperty("implementationStatus").GetString());
        Assert.Equal("ready", adapters["media.mpc"].GetProperty("implementationStatus").GetString());
        Assert.Equal("ready", adapters["media.ofs"].GetProperty("implementationStatus").GetString());
    }

    [Fact]
    public async Task State_websocket_ignores_malformed_client_frames()
    {
        var websocketClient = _factory.Server.CreateWebSocketClient();
        using var socket = await websocketClient.ConnectAsync(new Uri("ws://localhost/hubs/state"),
            CancellationToken.None);
        var buffer = new byte[4096];
        var initial = await socket.ReceiveAsync(buffer, CancellationToken.None);

        Assert.Equal(WebSocketMessageType.Text, initial.MessageType);
        Assert.Contains("state", Encoding.UTF8.GetString(buffer, 0, initial.Count), StringComparison.Ordinal);

        await socket.SendAsync(new byte[] { 0xff, 0x00 }, WebSocketMessageType.Binary, true,
            CancellationToken.None);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{not-json"), WebSocketMessageType.Text, true,
            CancellationToken.None);

        using var http = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/v1/status")).StatusCode);
        Assert.Equal(WebSocketState.Open, socket.State);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "test", CancellationToken.None);
    }

    [Fact]
    public async Task Settings_and_serial_device_contracts_are_available_without_secrets()
    {
        using var client = _factory.CreateClient();
        var settings = await client.GetFromJsonAsync<JsonElement>("/api/v1/settings");
        var serial = await client.GetFromJsonAsync<JsonElement>("/api/v1/devices/serial");

        Assert.Equal(1, settings.GetProperty("schemaVersion").GetInt32());
        Assert.True(settings.GetProperty("scriptsRoot").GetString()!.Length > 0);
        Assert.False(settings.GetProperty("fnosScriptAccess").GetProperty("available").GetBoolean());
        Assert.False(settings.TryGetProperty("authToken", out _));
        Assert.Equal(JsonValueKind.Array, serial.ValueKind);
    }

    [Fact]
    public async Task Fnos_script_access_reports_restart_and_applied_generations()
    {
        using var temp = new TemporaryDirectory();
        var configRoot = Path.Combine(temp.Path, "config");
        Directory.CreateDirectory(configRoot);
        var statePath = Path.Combine(configRoot, ".fnos-script-access.state");
        await File.WriteAllTextAsync(statePath,
            "schemaVersion=1\ngeneration=managed\nauthorizedDirectoryCount=0\nselectedDirectoryAvailable=0\n");
        var environment = new Dictionary<string, string?>
        {
            ["MFP_PLATFORM"] = "fnos",
            ["MFP_FNOS_SYSTEM_VERSION"] = "1.2.0401"
        };
        var running = new FnosScriptAccess(configRoot, environment);
        await running.StartAsync(CancellationToken.None);

        await File.WriteAllTextAsync(statePath,
            "schemaVersion=1\ngeneration=authorized\nauthorizedDirectoryCount=2\nselectedDirectoryAvailable=1\n");
        var pending = running.Snapshot();
        Assert.True(pending.Available);
        Assert.True(pending.ExternalRootConfigured);
        Assert.False(pending.ExternalRootActive);
        Assert.True(pending.RestartRequired);
        Assert.Equal(2, pending.AuthorizedDirectoryCount);
        Assert.Equal(0, pending.MountedDirectoryCount);

        var restarted = new FnosScriptAccess(configRoot, environment);
        await restarted.StartAsync(CancellationToken.None);
        var active = restarted.Snapshot();
        Assert.True(active.ExternalRootActive);
        Assert.False(active.RestartRequired);
        Assert.Equal(1, active.MountedDirectoryCount);
        Assert.Equal("1.2.0401", active.SystemVersion);
    }

    [Fact]
    public async Task Discovery_rejects_unsupported_media_kinds()
    {
        using var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/discovery/media-servers", new
        {
            kind = "plex",
            timeoutMilliseconds = 250
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Legacy_configuration_is_imported_once_without_overwriting_source()
    {
        var previous = Environment.GetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable);
        using var temp = new TemporaryDirectory();
        var source = Path.Combine(temp.Path, "desktop.json");
        var configRoot = Path.Combine(temp.Path, "config");
        await File.WriteAllTextAsync(source,
            "{\"ConfigVersion\":7,\"OutputTarget\":{\"Items\":[]},\"ApiKey\":\"omit-me\"}");
        Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, source);
        try
        {
            var service = new ConfigurationMigrationHostedService(
                new StorageOptions { ConfigRoot = configRoot },
                NullLogger<ConfigurationMigrationHostedService>.Instance);
            var sourceBefore = await File.ReadAllBytesAsync(source);
            await service.StartAsync(CancellationToken.None);

            Assert.Equal("migrated", service.Status.State);
            var migrated = await File.ReadAllTextAsync(Path.Combine(configRoot,
                ConfigurationMigrationHostedService.TargetFile));
            Assert.Contains("sourceConfigVersion", migrated, StringComparison.Ordinal);
            Assert.DoesNotContain("omit-me", migrated, StringComparison.Ordinal);
            Assert.Equal(sourceBefore, await File.ReadAllBytesAsync(source));

            var second = new ConfigurationMigrationHostedService(
                new StorageOptions { ConfigRoot = configRoot },
                NullLogger<ConfigurationMigrationHostedService>.Instance);
            await second.StartAsync(CancellationToken.None);
            Assert.Equal("already-present", second.Status.State);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task Legacy_configuration_reports_missing_source_without_writing_target()
    {
        var previous = Environment.GetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable);
        using var temp = new TemporaryDirectory();
        var source = Path.Combine(temp.Path, "missing.json");
        var configRoot = Path.Combine(temp.Path, "config");
        Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, source);
        try
        {
            var service = new ConfigurationMigrationHostedService(
                new StorageOptions { ConfigRoot = configRoot },
                NullLogger<ConfigurationMigrationHostedService>.Instance);

            await service.StartAsync(CancellationToken.None);

            Assert.Equal("source-not-found", service.Status.State);
            Assert.Equal("missing.json", service.Status.SourceFile);
            Assert.False(File.Exists(Path.Combine(configRoot, ConfigurationMigrationHostedService.TargetFile)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task Legacy_configuration_rejects_oversized_source_without_writing_target()
    {
        var previous = Environment.GetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable);
        using var temp = new TemporaryDirectory();
        var source = Path.Combine(temp.Path, "oversized.json");
        var configRoot = Path.Combine(temp.Path, "config");
        await using (var stream = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            stream.SetLength(4 * 1024 * 1024 + 1);
        Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, source);
        try
        {
            var service = new ConfigurationMigrationHostedService(
                new StorageOptions { ConfigRoot = configRoot },
                NullLogger<ConfigurationMigrationHostedService>.Instance);

            await service.StartAsync(CancellationToken.None);

            Assert.Equal("failed", service.Status.State);
            Assert.Contains("4 MiB", service.Status.Error, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(configRoot, ConfigurationMigrationHostedService.TargetFile)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task Legacy_configuration_rejects_source_and_target_symbolic_links()
    {
        var previous = Environment.GetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable);
        using var temp = new TemporaryDirectory();
        var sourceContent = Path.Combine(temp.Path, "source-content.json");
        var sourceLink = Path.Combine(temp.Path, "source-link.json");
        var configRoot = Path.Combine(temp.Path, "config");
        await File.WriteAllTextAsync(sourceContent, "{\"ConfigVersion\":1}");
        try
        {
            File.CreateSymbolicLink(sourceLink, sourceContent);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }

        Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, sourceLink);
        try
        {
            var sourceLinkService = new ConfigurationMigrationHostedService(
                new StorageOptions { ConfigRoot = configRoot },
                NullLogger<ConfigurationMigrationHostedService>.Instance);
            await sourceLinkService.StartAsync(CancellationToken.None);
            Assert.Equal("failed", sourceLinkService.Status.State);
            Assert.Contains("symlink", sourceLinkService.Status.Error, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(configRoot, ConfigurationMigrationHostedService.TargetFile)));

            Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, sourceContent);
            Directory.CreateDirectory(configRoot);
            var outside = Path.Combine(temp.Path, "outside-target.json");
            await File.WriteAllTextAsync(outside, "keep");
            File.CreateSymbolicLink(Path.Combine(configRoot, ConfigurationMigrationHostedService.TargetFile), outside);
            var targetLinkService = new ConfigurationMigrationHostedService(
                new StorageOptions { ConfigRoot = configRoot },
                NullLogger<ConfigurationMigrationHostedService>.Instance);
            await targetLinkService.StartAsync(CancellationToken.None);
            Assert.Equal("failed", targetLinkService.Status.State);
            Assert.Contains("symbolic", targetLinkService.Status.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("keep", await File.ReadAllTextAsync(outside));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task Legacy_configuration_honors_cancellation_before_reading_source()
    {
        var previous = Environment.GetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable);
        using var temp = new TemporaryDirectory();
        var source = Path.Combine(temp.Path, "cancelled.json");
        var configRoot = Path.Combine(temp.Path, "config");
        await File.WriteAllTextAsync(source, "{\"ConfigVersion\":1}");
        Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, source);
        try
        {
            var service = new ConfigurationMigrationHostedService(
                new StorageOptions { ConfigRoot = configRoot },
                NullLogger<ConfigurationMigrationHostedService>.Instance);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.StartAsync(cancellation.Token));
            Assert.False(File.Exists(Path.Combine(configRoot, ConfigurationMigrationHostedService.TargetFile)));
            Assert.Equal("disabled", service.Status.State);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ConfigurationMigrationHostedService.LegacyPathEnvironmentVariable, previous);
        }
    }

    [Fact]
    public void Explicit_key_root_survives_a_host_restart()
    {
        var previousKeys = Environment.GetEnvironmentVariable("MFP_KEYS_ROOT");
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        using var temp = new TemporaryDirectory();
        var keysRoot = Path.Combine(temp.Path, "keys");
        try
        {
            Environment.SetEnvironmentVariable("MFP_KEYS_ROOT", keysRoot);
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", Path.Combine(temp.Path, "config"));

            string protectedValue;
            using (var first = new WebApplicationFactory<MultiFunPlayer.Server.Program>())
            {
                var provider = first.Services.GetRequiredService<IDataProtectionProvider>();
                protectedValue = provider.CreateProtector("migration-test").Protect("persistent-payload");
            }

            var keyFiles = Directory.GetFiles(keysRoot, "*.xml");
            Assert.NotEmpty(keyFiles);

            using var restarted = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            var restartedProvider = restarted.Services.GetRequiredService<IDataProtectionProvider>();
            var restored = restartedProvider.CreateProtector("migration-test").Unprotect(protectedValue);
            Assert.Equal("persistent-payload", restored);
            Assert.Equal(keyFiles.Select(Path.GetFileName).OrderBy(name => name),
                Directory.GetFiles(keysRoot, "*.xml").Select(Path.GetFileName).OrderBy(name => name));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_KEYS_ROOT", previousKeys);
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
        }
    }

    [Fact]
    public void Removing_explicit_key_root_rejects_old_protected_data()
    {
        var previousKeys = Environment.GetEnvironmentVariable("MFP_KEYS_ROOT");
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        using var temp = new TemporaryDirectory();
        var keysRoot = Path.Combine(temp.Path, "keys");
        try
        {
            Environment.SetEnvironmentVariable("MFP_KEYS_ROOT", keysRoot);
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", Path.Combine(temp.Path, "config"));

            string protectedValue;
            using (var first = new WebApplicationFactory<MultiFunPlayer.Server.Program>())
            {
                var provider = first.Services.GetRequiredService<IDataProtectionProvider>();
                protectedValue = provider.CreateProtector("migration-test").Protect("removed-payload");
            }

            foreach (var keyFile in Directory.GetFiles(keysRoot, "*.xml"))
                File.Delete(keyFile);

            using var restarted = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            var restartedProvider = restarted.Services.GetRequiredService<IDataProtectionProvider>();
            Assert.Throws<CryptographicException>(() =>
                restartedProvider.CreateProtector("migration-test").Unprotect(protectedValue));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_KEYS_ROOT", previousKeys);
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
        }
    }

    [Fact]
    public async Task Persistent_volumes_survive_independent_host_instances()
    {
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        var previousKeys = Environment.GetEnvironmentVariable("MFP_KEYS_ROOT");
        var previousScripts = Environment.GetEnvironmentVariable("MFP_SCRIPTS_ROOT");
        var previousLogs = Environment.GetEnvironmentVariable("MFP_LOGS_ROOT");
        var previousAuth = Environment.GetEnvironmentVariable("MFP_AUTH_TOKEN");
        var previousPairing = Environment.GetEnvironmentVariable("MFP_PAIRING_TOKEN");
        using var temp = new TemporaryDirectory();
        try
        {
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", Path.Combine(temp.Path, "config"));
            Environment.SetEnvironmentVariable("MFP_KEYS_ROOT", Path.Combine(temp.Path, "keys"));
            Environment.SetEnvironmentVariable("MFP_SCRIPTS_ROOT", Path.Combine(temp.Path, "scripts"));
            Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", Path.Combine(temp.Path, "logs"));
            Environment.SetEnvironmentVariable("MFP_AUTH_TOKEN", null);
            Environment.SetEnvironmentVariable("MFP_PAIRING_TOKEN", null);

            string protectedValue;
            using (var first = new WebApplicationFactory<MultiFunPlayer.Server.Program>())
            {
                using var client = first.CreateClient();
                var upload = await client.PostAsJsonAsync("/api/v1/scripts", new
                {
                    id = "restart.funscript",
                    content = "{\"actions\":[{\"at\":0,\"pos\":50}]}"
                });
                Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

                var axis = await client.PutAsJsonAsync("/api/v1/device-axes/L0", new
                {
                    axis = "L0",
                    minimum = 0.1,
                    maximum = 0.9,
                    inverted = true,
                    interpolation = "Linear",
                    limitEnabled = false
                });
                Assert.Equal(HttpStatusCode.OK, axis.StatusCode);

                var logs = first.Services.GetRequiredService<RuntimeLogStore>();
                logs.Add(LogLevel.Warning, "restart.test", new EventId(93),
                    "persistent volume marker");

                var provider = first.Services.GetRequiredService<IDataProtectionProvider>();
                protectedValue = provider.CreateProtector("restart-test").Protect("persistent-payload");
            }

            using var restarted = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var restartedClient = restarted.CreateClient();
            var scripts = await restartedClient.GetFromJsonAsync<JsonElement>("/api/v1/scripts");
            Assert.Contains(scripts.EnumerateArray(), item =>
                item.GetProperty("id").GetString() == "restart.funscript");

            var deviceAxes = await restartedClient.GetFromJsonAsync<JsonElement>("/api/v1/device-axes");
            Assert.Contains(deviceAxes.EnumerateArray(), item =>
                item.GetProperty("axis").GetString() == "L0"
                && item.GetProperty("inverted").GetBoolean());

            var persistedLogs = await restartedClient.GetAsync("/api/v1/logs/file");
            Assert.Equal(HttpStatusCode.OK, persistedLogs.StatusCode);
            Assert.Contains("restart.test", await persistedLogs.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);

            var restartedProvider = restarted.Services.GetRequiredService<IDataProtectionProvider>();
            Assert.Equal("persistent-payload",
                restartedProvider.CreateProtector("restart-test").Unprotect(protectedValue));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
            Environment.SetEnvironmentVariable("MFP_KEYS_ROOT", previousKeys);
            Environment.SetEnvironmentVariable("MFP_SCRIPTS_ROOT", previousScripts);
            Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", previousLogs);
            Environment.SetEnvironmentVariable("MFP_AUTH_TOKEN", previousAuth);
            Environment.SetEnvironmentVariable("MFP_PAIRING_TOKEN", previousPairing);
        }
    }

    [Fact]
    public async Task Backend_output_continues_after_state_websocket_disconnect()
    {
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        var previousLogs = Environment.GetEnvironmentVariable("MFP_LOGS_ROOT");
        using var temp = new TemporaryDirectory();
        Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", Path.Combine(temp.Path, "config"));
        Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", Path.Combine(temp.Path, "logs"));
        try
        {
            using var factory = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var client = factory.CreateClient();
            var create = await client.PostAsJsonAsync("/api/v1/output-targets", new
            {
                id = "browser-disconnect-file",
                name = "Browser disconnect file",
                protocol = "file",
                endpoint = "browser-disconnect.tcode",
                enabled = true,
                autoConnect = true,
                updateRateHz = 20
            });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);

            var outputPath = Path.Combine(temp.Path, "logs", "browser-disconnect.tcode");
            var load = await client.PostAsync("/api/v1/scripts/load", new StringContent(
                "{\"name\":\"disconnect.funscript\",\"axis\":\"L0\",\"content\":{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":10000,\"pos\":100}]}}",
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, load.StatusCode);

            // Connect the browser while playback is still stopped. This
            // proves that the output loop remains independent after a client
            // disconnects during an active stream, rather than only after a
            // playback run that never had a browser attached.
            var websocketClient = factory.Server.CreateWebSocketClient();
            using var socket = await websocketClient.ConnectAsync(new Uri("ws://localhost/hubs/state"),
                CancellationToken.None);
            var initialBuffer = new byte[4096];
            var initial = await socket.ReceiveAsync(initialBuffer, CancellationToken.None);
            Assert.Equal(WebSocketMessageType.Text, initial.MessageType);

            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/v1/player/play", null)).StatusCode);

            var startedOutput = false;
            for (var attempt = 0; attempt < 40; attempt++)
            {
                if (File.Exists(outputPath)
                    && (await File.ReadAllTextAsync(outputPath)).Contains("L", StringComparison.Ordinal))
                {
                    startedOutput = true;
                    break;
                }

                await Task.Delay(50);
            }

            Assert.True(startedOutput, "The output target did not receive a frame while the browser was connected.");
            var beforeDisconnectLength = new FileInfo(outputPath).Length;

            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "browser closed",
                CancellationToken.None);
            var broadcaster = factory.Services.GetRequiredService<StateBroadcaster>();
            for (var attempt = 0; attempt < 20 && broadcaster.ClientCount != 0; attempt++)
                await Task.Delay(25);
            Assert.Equal(0, broadcaster.ClientCount);

            var receivedOutputAfterDisconnect = false;
            for (var attempt = 0; attempt < 40; attempt++)
            {
                if (new FileInfo(outputPath).Length > beforeDisconnectLength)
                {
                    receivedOutputAfterDisconnect = true;
                    break;
                }

                await Task.Delay(50);
            }

            Assert.True(receivedOutputAfterDisconnect,
                "The output target stopped receiving frames after the browser disconnected.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
            Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", previousLogs);
        }
    }

    [Fact]
    public void Script_catalog_upload_is_json_validated_and_symlink_safe()
    {
        using var temp = new TemporaryDirectory();
        var catalog = new ScriptCatalog(temp.Path);

        Assert.True(catalog.TryWrite("demo.funscript", "{\"actions\":[]}", false,
            out var descriptor, out _, out _));
        Assert.Equal("demo.funscript", descriptor!.Id);
        Assert.False(catalog.TryWrite("demo.funscript", "{\"actions\":[]}", false,
            out _, out _, out var conflict));
        Assert.True(conflict);
        Assert.False(catalog.TryWrite("bad.funscript", "not-json", false,
            out _, out var error, out _));
        Assert.Contains("valid JSON", error, StringComparison.Ordinal);

        var outside = Path.Combine(temp.Path, "outside.json");
        File.WriteAllText(outside, "{\"actions\":[]}");
        var linked = Path.Combine(temp.Path, "linked.funscript");
        File.CreateSymbolicLink(linked, outside);
        Assert.False(catalog.TryRead("linked.funscript", out _));
    }

    [Fact]
    public async Task Script_upload_endpoint_writes_below_the_configured_root()
    {
        var previous = Environment.GetEnvironmentVariable("MFP_SCRIPTS_PATH");
        using var temp = new TemporaryDirectory();
        Environment.SetEnvironmentVariable("MFP_SCRIPTS_PATH", temp.Path);
        try
        {
            using var factory = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var client = factory.CreateClient();
            var upload = await client.PostAsJsonAsync("/api/v1/scripts", new
            {
                id = "http-upload.funscript",
                content = "{\"actions\":[]}"
            });
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
            Assert.True(File.Exists(Path.Combine(temp.Path, "http-upload.funscript")));

            var conflict = await client.PostAsJsonAsync("/api/v1/scripts", new
            {
                id = "http-upload.funscript",
                content = "{\"actions\":[]}"
            });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

            var traversal = await client.PostAsJsonAsync("/api/v1/scripts", new
            {
                id = "../outside.funscript",
                content = "{\"actions\":[]}"
            });
            Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);

            var multiAxis = await client.PostAsJsonAsync("/api/v1/scripts", new
            {
                id = "multi-axis.funscript",
                content = "{\"actions\":[{\"at\":0,\"pos\":25}],\"axes\":[{\"id\":\"R2\",\"actions\":[{\"at\":1000,\"pos\":75}]}]}"
            });
            Assert.Equal(HttpStatusCode.Created, multiAxis.StatusCode);

            var loaded = await client.PostAsJsonAsync("/api/v1/scripts/load", new
            {
                id = "multi-axis.funscript"
            });
            Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
            var status = await loaded.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(status.GetProperty("axes").TryGetProperty("L0", out _));
            Assert.True(status.GetProperty("axes").TryGetProperty("R2", out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_SCRIPTS_PATH", previous);
        }
    }

    [Fact]
    public async Task Output_target_registry_persists_and_manages_file_transport()
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        using var engine = new MultiFunPlayer.Application.HeadlessPlayerEngine();
        await using var registry = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance);
        await registry.StartAsync(CancellationToken.None);

        var invalid = await registry.CreateAsync(new OutputTargetDefinition(
            "outside", "Outside", "file", "../outside.tcode"));
        Assert.Equal(OutputTargetOperationStatus.Invalid, invalid.Status);

        var invalidRate = await registry.CreateAsync(new OutputTargetDefinition(
            "invalid-rate", "Invalid rate", "file", "invalid-rate.tcode", UpdateRateHz: 334));
        Assert.Equal(OutputTargetOperationStatus.Invalid, invalidRate.Status);

        var created = await registry.CreateAsync(new OutputTargetDefinition(
            "file-1", "File target", "file", "runtime.tcode", UpdateRateHz: 5));
        Assert.Equal(OutputTargetOperationStatus.Success, created.Status);
        Assert.True(created.Target!.Connected);
        Assert.Equal(5, created.Target.UpdateRateHz);
        var outputPath = Path.Combine(storage.LogsRoot, "runtime.tcode");
        Assert.True(File.Exists(outputPath));

        var duplicate = await registry.CreateAsync(new OutputTargetDefinition(
            "file-1", "Duplicate", "file", "duplicate.tcode"));
        Assert.Equal(OutputTargetOperationStatus.Conflict, duplicate.Status);
        Assert.Equal("file-1", Assert.Single(registry.List()).Id);

        await registry.DisconnectAsync("file-1");
        Assert.False(Assert.Single(registry.List()).Connected);
        Assert.Equal(0, Assert.Single(registry.List()).SentFrames);
        Assert.Equal(0, Assert.Single(registry.List()).DroppedFrames);
        Assert.Equal(0, Assert.Single(registry.List()).FailedFrames);
        Assert.Equal(OutputTargetOperationStatus.Success,
            (await registry.ConnectAsync("file-1")).Status);
        Assert.Equal(1, Assert.Single(registry.List()).Reconnects);

        var parsed = FunscriptReader.Default.FromText("runtime.funscript", "test",
            "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}");
        Assert.True(parsed.IsSuccess);
        engine.Load(parsed.Resource, "L0");
        engine.Play();
        engine.Seek(TimeSpan.FromMilliseconds(500)); // explicit boundary is sent even before the first cadence deadline
        var fileFrame = string.Empty;
        for (var attempt = 0; attempt < 40 && !fileFrame.Contains("L0500", StringComparison.Ordinal); attempt++)
        {
            if (File.Exists(outputPath))
                fileFrame = await File.ReadAllTextAsync(outputPath);
            if (!fileFrame.Contains("L0500", StringComparison.Ordinal))
                await Task.Delay(10);
        }
        Assert.Contains("L0500", fileFrame, StringComparison.Ordinal);

        await registry.DisconnectAsync("file-1");
        await registry.StopAsync(CancellationToken.None);

        await using var restarted = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance);
        await restarted.StartAsync(CancellationToken.None);
        Assert.Equal("file-1", Assert.Single(restarted.List()).Id);
        Assert.Equal(5, Assert.Single(restarted.List()).UpdateRateHz);
        Assert.Equal(OutputTargetOperationStatus.Success,
            (await restarted.DeleteAsync("file-1")).Status);
        Assert.Empty(restarted.List());
    }

    [Fact]
    public async Task TCode_axis_overrides_are_per_target_persisted_and_reach_wire()
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        using var engine = new HeadlessPlayerEngine();
        await using var registry = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance);
        await registry.StartAsync(CancellationToken.None);

        var invalid = new Dictionary<string, TCodeAxisSettings> { ["L0"] = new(Minimum: 0.9, Maximum: 0.2) };
        Assert.Equal(OutputTargetOperationStatus.Invalid, (await registry.CreateAsync(new(
            "invalid", "Invalid", "file", "invalid.tcode", TCodeAxes: invalid))).Status);
        Assert.Equal(OutputTargetOperationStatus.Invalid, (await registry.CreateAsync(new(
            "bad-digits", "Bad digits", "file", "invalid.tcode", TCodeOutputPrecision: 9))).Status);
        Assert.Equal(OutputTargetOperationStatus.Invalid, (await registry.CreateAsync(new(
            "not-tcode", "Not TCode", "buttplug", "ws://localhost:12345", TCodeOutputPrecision: 3))).Status);
        Assert.Equal(OutputTargetOperationStatus.Invalid, (await registry.CreateAsync(new(
            "polled", "Polled", "file", "not-created.tcode", UpdateType: "PolledUpdate"))).Status);
        Assert.Equal(OutputTargetOperationStatus.Invalid, (await registry.CreateAsync(new(
            "not-tcode-timing", "Non-TCode timing", "buttplug", "ws://localhost:12345", OffloadElapsedTime: true))).Status);
        var narrow = new Dictionary<string, TCodeAxisSettings>
        {
            ["L0"] = new(Minimum: 0.25, Maximum: 0.75), ["R0"] = new(Enabled: false)
        };
        var wide = new Dictionary<string, TCodeAxisSettings> { ["L0"] = new(Minimum: 0, Maximum: 1) };
        Assert.True((await registry.CreateAsync(new("narrow", "Narrow", "file", "narrow.tcode", TCodeAxes: narrow, TCodeOutputPrecision: 3))).Target!.Connected);
        Assert.True((await registry.CreateAsync(new("wide", "Wide", "file", "wide.tcode", TCodeAxes: wide, SendDirtyValuesOnly: true, OffloadElapsedTime: true, UpdateType: "FixedUpdate"))).Target!.Connected);
        var values = new Dictionary<string, double> { ["L0"] = 1, ["R0"] = 0.5 };
        Assert.Equal(2, registry.PublishPose(new(TimeSpan.Zero, values)));

        async Task<string> ReadWire(string id)
        {
            var outputPath = Path.Combine(storage.LogsRoot, $"{id}.tcode");
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var text = await File.ReadAllTextAsync(outputPath);
                if (text.EndsWith('\n')) return text;
                await Task.Delay(10);
            }
            return string.Empty;
        }
        var narrowWire = await ReadWire("narrow");
        var wideWire = await ReadWire("wide");
        var l0 = DeviceAxis.IsInitialized ? DeviceAxis.Parse("L0") : null;
        Assert.StartsWith("L0749", narrowWire);
        Assert.DoesNotContain("R0", narrowWire, StringComparison.Ordinal);
        Assert.StartsWith(l0 is null ? "L0999" : DeviceAxis.ToString(l0, 1), wideWire);
        Assert.Contains("R0500", wideWire, StringComparison.Ordinal);
        Assert.Equal(1, values["L0"]);

        await registry.StopAsync(CancellationToken.None);
        await using var restarted = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance);
        await restarted.StartAsync(CancellationToken.None);
        var narrowAfterRestart = Assert.Single(restarted.List(), target => target.Id == "narrow");
        Assert.Equal(3, narrowAfterRestart.TCodeOutputPrecision);
        var wideAfterRestart = Assert.Single(restarted.List(), target => target.Id == "wide");
        Assert.Null(wideAfterRestart.TCodeOutputPrecision);
        Assert.True(wideAfterRestart.SendDirtyValuesOnly);
        Assert.True(wideAfterRestart.OffloadElapsedTime);
        Assert.Equal("FixedUpdate", wideAfterRestart.UpdateType);
        var saved = narrowAfterRestart.TCodeAxes!;
        Assert.False(saved["R0"].Enabled);
        Assert.Equal(0.25, saved["L0"].Minimum);
    }

    [Fact]
    public async Task Output_target_at_engine_tick_rate_is_not_sampled_twice()
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MultiFunPlayer:TickHz"] = "20"
        }).Build();
        using var engine = new MultiFunPlayer.Application.HeadlessPlayerEngine();
        await using var registry = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance, configuration: configuration);
        await registry.StartAsync(CancellationToken.None);

        var created = await registry.CreateAsync(new OutputTargetDefinition(
            "file-max-rate", "Maximum-rate file target", "file", "max-rate.tcode",
            UpdateRateHz: 20));
        Assert.Equal(OutputTargetOperationStatus.Success, created.Status);

        var parsed = FunscriptReader.Default.FromText("max-rate.funscript", "test",
            "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}");
        Assert.True(parsed.IsSuccess);
        engine.Load(parsed.Resource, "L0");
        engine.Play();
        var before = Assert.Single(registry.List());

        foreach (var milliseconds in new[] { 0, 46, 90, 136, 180 })
            engine.Tick(TimeSpan.FromMilliseconds(milliseconds));

        var after = Assert.Single(registry.List());
        Assert.Equal(before.SentFrames + 5, after.SentFrames);
        Assert.Equal(before.CoalescedFrames, after.CoalescedFrames);
        Assert.Equal(0, after.FailedFrames);
    }

    [Fact]
    public async Task Output_target_recovers_when_tcp_endpoint_becomes_available()
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        using var engine = new MultiFunPlayer.Application.HeadlessPlayerEngine();
        await using var registry = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance);
        await registry.StartAsync(CancellationToken.None);

        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        var definition = new OutputTargetDefinition("tcp-recovery", "TCP recovery", "tcp",
            $"127.0.0.1:{port}", Enabled: true, AutoConnect: false);
        Assert.Equal(OutputTargetOperationStatus.Success,
            (await registry.CreateAsync(definition)).Status);

        var failed = await registry.ConnectAsync(definition.Id);
        Assert.Equal(OutputTargetOperationStatus.Failed, failed.Status);
        Assert.False(failed.Target!.Connected);
        Assert.False(string.IsNullOrWhiteSpace(failed.Target.LastError));

        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var acceptedTask = listener.AcceptTcpClientAsync();
        var recovered = await registry.ConnectAsync(definition.Id);
        Assert.Equal(OutputTargetOperationStatus.Success, recovered.Status);
        Assert.True(recovered.Target!.Connected);
        using var accepted = await acceptedTask.WaitAsync(TimeSpan.FromSeconds(2));

        await registry.DisconnectAsync(definition.Id);
        Assert.False(Assert.Single(registry.List()).Connected);
    }

    [Fact]
    public async Task Output_target_registry_routes_tcp_udp_and_websocket_frames()
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        using var engine = new MultiFunPlayer.Application.HeadlessPlayerEngine();
        await using var registry = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance);
        await registry.StartAsync(CancellationToken.None);

        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        var tcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var tcpAccept = tcpListener.AcceptTcpClientAsync();

        using var udpReceiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpPort = ((IPEndPoint)udpReceiver.Client.LocalEndPoint!).Port;

        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var webSocketPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        var webSocketAccepted = new TaskCompletionSource<WebSocket>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var webSocketFrame = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, webSocketPort));
        var webApp = builder.Build();
        webApp.UseWebSockets();
        webApp.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var socket = await context.WebSockets.AcceptWebSocketAsync();
            webSocketAccepted.TrySetResult(socket);
            var buffer = new byte[4096];
            try
            {
                while (socket.State == WebSocketState.Open
                    && !context.RequestAborted.IsCancellationRequested)
                {
                    var result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                    if (result.MessageType == WebSocketMessageType.Close)
                        break;
                    if (result.MessageType == WebSocketMessageType.Text && result.EndOfMessage)
                    {
                        var payload = Encoding.UTF8.GetString(buffer, 0, result.Count);
                        if (payload.Contains("L0500", StringComparison.Ordinal))
                            webSocketFrame.TrySetResult(payload);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Kestrel cancels the request when the simulator is stopped.
            }
            finally
            {
                socket.Dispose();
            }
        });
        await webApp.StartAsync();

        try
        {
            foreach (var definition in new[]
            {
                new OutputTargetDefinition("tcp-loopback", "TCP loopback", "tcp",
                    $"127.0.0.1:{tcpPort}", Enabled: true, AutoConnect: false),
                new OutputTargetDefinition("udp-loopback", "UDP loopback", "udp",
                    $"127.0.0.1:{udpPort}", Enabled: true, AutoConnect: false),
                new OutputTargetDefinition("websocket-loopback", "WebSocket loopback", "websocket",
                    $"ws://127.0.0.1:{webSocketPort}/output", Enabled: true, AutoConnect: false)
            })
            {
                var created = await registry.CreateAsync(definition);
                Assert.Equal(OutputTargetOperationStatus.Success, created.Status);
                var connected = await registry.ConnectAsync(definition.Id);
                Assert.Equal(OutputTargetOperationStatus.Success, connected.Status);
                Assert.True(connected.Target!.Connected);
            }

            var acceptedWebSocket = await webSocketAccepted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            DeviceAxis.InitializeDefaults();
            var parsed = FunscriptReader.Default.FromText("network.funscript", "test",
                "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}],"
                + "\"axes\":[{\"id\":\"R2\",\"actions\":[{\"at\":0,\"pos\":100},"
                + "{\"at\":1000,\"pos\":0}]}]}");
            Assert.True(parsed.IsMultiAxis);
            engine.Load(parsed.Resources);
            engine.Play();
            engine.Tick(TimeSpan.FromMilliseconds(500));

            using var acceptedTcp = await tcpAccept.WaitAsync(TimeSpan.FromSeconds(2));
            var tcpBuffer = new byte[256];
            var tcpText = new StringBuilder();
            for (var attempt = 0; attempt < 8
                && !tcpText.ToString().Contains("L0500", StringComparison.Ordinal); attempt++)
            {
                var tcpCount = await acceptedTcp.GetStream().ReadAsync(tcpBuffer)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                if (tcpCount == 0)
                    break;
                tcpText.Append(Encoding.UTF8.GetString(tcpBuffer, 0, tcpCount));
            }

            var udpText = string.Empty;
            for (var attempt = 0; attempt < 8
                && !udpText.Contains("L0500", StringComparison.Ordinal); attempt++)
            {
                var udpPayload = await udpReceiver.ReceiveAsync()
                    .WaitAsync(TimeSpan.FromSeconds(2));
                udpText = Encoding.UTF8.GetString(udpPayload.Buffer);
            }
            var webSocketPayload = await webSocketFrame.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Contains("L0500", tcpText.ToString(), StringComparison.Ordinal);
            Assert.Contains("L0500", udpText, StringComparison.Ordinal);
            Assert.Contains("L0500", webSocketPayload, StringComparison.Ordinal);
            foreach (var target in registry.List())
            {
                Assert.True(target.Connected);
                Assert.True(target.SentFrames >= 1);
                Assert.Equal(0, target.FailedFrames);
            }

            foreach (var id in new[] { "tcp-loopback", "udp-loopback", "websocket-loopback" })
            {
                var disconnected = await registry.DisconnectAsync(id);
                Assert.Equal(OutputTargetOperationStatus.Success, disconnected.Status);
                Assert.False(disconnected.Target!.Connected);
            }
        }
        finally
        {
            await registry.StopAsync(CancellationToken.None);
            await webApp.StopAsync();
            await webApp.DisposeAsync();
        }
    }

    [Fact]
    public async Task Output_target_registry_routes_the_handy_adapter_without_persisting_key()
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        var paths = new List<string>();
        using var engine = new MultiFunPlayer.Application.HeadlessPlayerEngine();
        await using var registry = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance, () => "test-secret-key",
            () => new HandyRegistryHandler(paths));
        await registry.StartAsync(CancellationToken.None);

        var created = await registry.CreateAsync(new OutputTargetDefinition(
            "handy-1", "Handy", "the-handy", "https://simulator.invalid/api/handy/v2/",
            SourceAxis: "L0"));
        Assert.Equal(OutputTargetOperationStatus.Success, created.Status);
        Assert.True(created.Target!.Connected);
        Assert.Equal(new[] { "/connected", "/info", "/mode", "/servertime" }, paths);

        await registry.DisconnectAsync("handy-1");
        Assert.False(Assert.Single(registry.List()).Connected);
        Assert.Equal(OutputTargetOperationStatus.Success,
            (await registry.ConnectAsync("handy-1")).Status);
        Assert.Equal(8, paths.Count);

        var persisted = await File.ReadAllTextAsync(Path.Combine(storage.ConfigRoot,
            "output-targets.json"));
        Assert.DoesNotContain("test-secret-key", persisted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Output_target_http_contract_supports_create_connect_and_delete()
    {
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        var previousLogs = Environment.GetEnvironmentVariable("MFP_LOGS_ROOT");
        using var temp = new TemporaryDirectory();
        Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", Path.Combine(temp.Path, "config"));
        Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", Path.Combine(temp.Path, "logs"));
        try
        {
            using var factory = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var client = factory.CreateClient();
            var create = await client.PostAsJsonAsync("/api/v1/output-targets", new
            {
                id = "http-file",
                name = "HTTP file",
                protocol = "file",
                endpoint = "http.tcode",
                enabled = false,
                autoConnect = false,
                deviceName = "Simulated Toy",
                deviceIndex = 2,
                actuatorType = "Linear",
                actuatorIndex = 1,
                durationMilliseconds = 125
            });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);

            var draftTest = await client.PostAsJsonAsync("/api/v1/output-targets/test", new
            {
                protocol = "file",
                endpoint = "draft-test.tcode",
                enabled = true,
                autoConnect = false
            });
            Assert.Equal(HttpStatusCode.OK, draftTest.StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await client.PostAsync("/api/v1/output-targets/http-file/test", null)).StatusCode);

            var connect = await client.PostAsync("/api/v1/output-targets/http-file/connect", null);
            Assert.Equal(HttpStatusCode.OK, connect.StatusCode);
            var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/output-targets");
            Assert.Contains(list.EnumerateArray(), item =>
                item.GetProperty("id").GetString() == "http-file"
                && item.GetProperty("connected").GetBoolean()
                && item.GetProperty("sentFrames").GetInt64() >= 0
                && item.GetProperty("droppedFrames").GetInt64() >= 0
                && item.GetProperty("coalescedFrames").GetInt64()
                    == item.GetProperty("droppedFrames").GetInt64()
                && item.GetProperty("failedFrames").GetInt64() >= 0
                && item.GetProperty("reconnects").GetInt64() == 0
                && (item.GetProperty("lastSentAtUtc").ValueKind is JsonValueKind.Null
                    or JsonValueKind.String)
                && item.GetProperty("deviceName").GetString() == "Simulated Toy"
                && item.GetProperty("deviceIndex").GetUInt32() == 2
                && item.GetProperty("actuatorType").GetString() == "Linear"
                && item.GetProperty("actuatorIndex").GetUInt32() == 1
                && item.GetProperty("durationMilliseconds").GetInt32() == 125);

            var delete = await client.DeleteAsync("/api/v1/output-targets/http-file");
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
            Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", previousLogs);
        }
    }

    [Fact]
    public async Task Media_source_registry_persists_direct_network_capabilities()
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions { ConfigRoot = Path.Combine(temp.Path, "config") };
        await using var registry = new MediaSourceRegistry(storage,
            NullLogger<MediaSourceRegistry>.Instance);
        await registry.StartAsync(CancellationToken.None);

        var internalSource = await registry.CreateAsync(new MediaSourceDefinition(
            "timeline", "Internal timeline", "internal", string.Empty));
        Assert.Equal(MediaSourceOperationStatus.Success, internalSource.Status);
        Assert.True(internalSource.Source!.Connected);
        Assert.Equal("ready", internalSource.Source.ImplementationStatus);

        var remote = await registry.CreateAsync(new MediaSourceDefinition(
            "jellyfin", "Jellyfin", "jellyfin", "https://media.example.local"));
        Assert.Equal(MediaSourceOperationStatus.Success, remote.Status);
        Assert.False(remote.Source!.Connected);
        Assert.Equal("ready", remote.Source.ImplementationStatus);
        Assert.Contains("API key", remote.Source.LastError, StringComparison.OrdinalIgnoreCase);

        var credentials = await registry.CreateAsync(new MediaSourceDefinition(
            "unsafe", "Unsafe", "emby", "https://media.example.local/?token=secret"));
        Assert.Equal(MediaSourceOperationStatus.Invalid, credentials.Status);
        Assert.Equal(2, registry.List().Count);

        await registry.StopAsync(CancellationToken.None);
        await using var restarted = new MediaSourceRegistry(storage,
            NullLogger<MediaSourceRegistry>.Instance);
        await restarted.StartAsync(CancellationToken.None);
        Assert.Equal(new[] { "jellyfin", "timeline" },
            restarted.List().Select(source => source.Id).OrderBy(id => id).ToArray());
        Assert.True(restarted.List().Single(source => source.Id == "timeline").Connected);
    }

    [Fact]
    public async Task Media_source_registry_connects_jellyfin_adapter_without_persisting_token()
    {
        var previous = Environment.GetEnvironmentVariable("MFP_TEST_MEDIA_TOKEN");
        Environment.SetEnvironmentVariable("MFP_TEST_MEDIA_TOKEN", "token-not-persisted");
        using var temp = new TemporaryDirectory();
        try
        {
            var storage = new StorageOptions { ConfigRoot = Path.Combine(temp.Path, "config") };
            await using var registry = new MediaSourceRegistry(storage,
                NullLogger<MediaSourceRegistry>.Instance,
                networkFactory: new StubNetworkFactory());
            await registry.StartAsync(CancellationToken.None);

            var result = await registry.CreateAsync(new MediaSourceDefinition(
                "jellyfin", "Jellyfin", "jellyfin", "https://media.example.local",
                DeviceId: "browser-1", SecretRef: "MFP_TEST_MEDIA_TOKEN"));

            Assert.Equal(MediaSourceOperationStatus.Success, result.Status);
            Assert.True(result.Source!.Connected);
            Assert.Equal("ready", result.Source.ImplementationStatus);
            Assert.Equal("browser-1", result.Source.DeviceId);
            Assert.Equal("/media/remote.mp4", result.Source.MediaState!.Path);
            Assert.Equal(2.5, result.Source.MediaState.PositionSeconds);
            Assert.Equal(MediaSourceOperationStatus.Success,
                (await registry.PlayAsync("jellyfin")).Status);
            Assert.Equal(MediaSourceOperationStatus.Success,
                (await registry.PauseAsync("jellyfin")).Status);
            var beforeSeek = registry.GetClock("jellyfin")!;
            var nearby = TimeSpan.FromSeconds(beforeSeek.State.PositionSeconds + 0.05);
            Assert.Equal(MediaSourceOperationStatus.Success, (await registry.SeekAsync("jellyfin", nearby)).Status);
            Assert.Equal(beforeSeek.SeekRevision + 1, registry.GetClock("jellyfin")!.SeekRevision);
            Assert.Equal(MediaSourceOperationStatus.Invalid,
                (await registry.SeekAsync("jellyfin", TimeSpan.FromSeconds(-1))).Status);
            Assert.Equal(beforeSeek.SeekRevision + 1, registry.GetClock("jellyfin")!.SeekRevision);
            var updated = await registry.UpdateAsync("jellyfin", new MediaSourceDefinition(
                "jellyfin", "Renamed Jellyfin", "jellyfin", "https://media.example.local",
                DeviceId: "browser-1"));
            Assert.Equal(MediaSourceOperationStatus.Success, updated.Status);
            var persisted = await File.ReadAllTextAsync(Path.Combine(storage.ConfigRoot, "media-sources.json"));
            Assert.Contains("MFP_TEST_MEDIA_TOKEN", persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("token-not-persisted", persisted, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_TEST_MEDIA_TOKEN", previous);
        }
    }

    [Theory]
    [InlineData("vlc")]
    [InlineData("mpc")]
    public async Task Media_source_registry_connects_http_player_adapters(string kind)
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions { ConfigRoot = Path.Combine(temp.Path, "config") };
        await using var registry = new MediaSourceRegistry(storage,
            NullLogger<MediaSourceRegistry>.Instance,
            networkFactory: new StubNetworkFactory(),
            secretProvider: _ => "test-token");
        await registry.StartAsync(CancellationToken.None);

        var result = await registry.CreateAsync(new MediaSourceDefinition(
            kind, kind.ToUpperInvariant(), kind, "http://media.example.local",
            DeviceId: "remote-player"));

        Assert.Equal(MediaSourceOperationStatus.Success, result.Status);
        Assert.True(result.Source!.Connected);
        Assert.Equal("ready", result.Source.ImplementationStatus);
        Assert.Equal("/media/remote.mp4", result.Source.MediaState!.Path);
        Assert.Equal(2.5, result.Source.MediaState.PositionSeconds);
        Assert.Equal(MediaSourceOperationStatus.Success, (await registry.PlayAsync(kind)).Status);
        Assert.Equal(MediaSourceOperationStatus.Success, (await registry.PauseAsync(kind)).Status);
        Assert.Equal(MediaSourceOperationStatus.Success,
            (await registry.SeekAsync(kind, TimeSpan.FromSeconds(4))).Status);
    }

    [Fact]
    public async Task Media_source_http_contract_exposes_capability_state_and_rejects_credentials()
    {
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        using var temp = new TemporaryDirectory();
        Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", Path.Combine(temp.Path, "config"));
        try
        {
            using var factory = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var client = factory.CreateClient();
            var draftTest = await client.PostAsJsonAsync("/api/v1/media-sources/test", new
            {
                kind = "internal",
                endpoint = string.Empty,
                enabled = true,
                autoConnect = false
            });
            Assert.Equal(HttpStatusCode.OK, draftTest.StatusCode);
            Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/api/v1/media-sources"))
                .EnumerateArray());

            var internalCreate = await client.PostAsJsonAsync("/api/v1/media-sources", new
            {
                id = "internal-test",
                name = "Internal test",
                kind = "internal",
                endpoint = string.Empty,
                enabled = false,
                autoConnect = false
            });
            Assert.Equal(HttpStatusCode.Created, internalCreate.StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await client.PostAsync("/api/v1/media-sources/internal-test/test", null)).StatusCode);

            var create = await client.PostAsJsonAsync("/api/v1/media-sources", new
            {
                id = "remote-jellyfin",
                name = "Remote Jellyfin",
                kind = "jellyfin",
                endpoint = "https://media.example.local",
                autoConnect = true,
                deviceId = "browser-session-1",
                secretRef = "MFP_TEST_MEDIA_TOKEN"
            });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var created = await create.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ready", created.GetProperty("implementationStatus").GetString());
            Assert.False(created.GetProperty("connected").GetBoolean());
            Assert.Equal("browser-session-1", created.GetProperty("deviceId").GetString());
            Assert.True(created.GetProperty("controls").GetProperty("canPlayPause").GetBoolean());
            Assert.True(created.GetProperty("controls").GetProperty("canSeek").GetBoolean());
            Assert.False(created.GetProperty("controls").GetProperty("canSetPlaybackSpeed").GetBoolean());
            Assert.DoesNotContain("secretRef", created.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("API key", created.GetProperty("lastError").GetString(),
                StringComparison.OrdinalIgnoreCase);

            var connect = await client.PostAsync("/api/v1/media-sources/remote-jellyfin/connect", null);
            Assert.Equal(HttpStatusCode.BadGateway, connect.StatusCode);
            Assert.Equal(HttpStatusCode.BadGateway,
                (await client.PostAsync("/api/v1/media-sources/remote-jellyfin/play", null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PostAsJsonAsync("/api/v1/media-sources/remote-jellyfin/seek",
                    new { positionSeconds = -1 })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PostAsJsonAsync("/api/v1/media-sources/remote-jellyfin/speed",
                    new { playbackSpeed = 8 })).StatusCode);

            var invalid = await client.PostAsJsonAsync("/api/v1/media-sources", new
            {
                id = "unsafe-media",
                name = "Unsafe",
                kind = "emby",
                endpoint = "https://media.example.local/?api-key=secret"
            });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

            var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/media-sources");
            Assert.Contains(list.EnumerateArray(), item =>
                item.GetProperty("id").GetString() == "remote-jellyfin");
            Assert.Equal(HttpStatusCode.NoContent,
                (await client.DeleteAsync("/api/v1/media-sources/remote-jellyfin")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent,
                (await client.DeleteAsync("/api/v1/media-sources/internal-test")).StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
        }
    }

    [Fact]
    public async Task Named_HTTP_route_keeps_polled_TCP_connections_independent_from_fixed_and_from_reconnects()
    {
        using var temp = new TemporaryDirectory();
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(new StorageOptions
            {
                ConfigRoot = Path.Combine(temp.Path, "config"),
                LogsRoot = Path.Combine(temp.Path, "logs"),
                ScriptsRoot = Path.Combine(temp.Path, "scripts")
            });
            services.AddSingleton(new ScriptCatalog(Path.Combine(temp.Path, "scripts")));
        }));
        using var client = factory.CreateClient();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var endpoint = listener.LocalEndpoint.ToString();
        const string script = "polled-fixture.funscript";
        const string content = """
            {"actions":[{"at":1000,"pos":20},{"at":1500,"pos":90},{"at":1750,"pos":10},{"at":2250,"pos":50}]}
            """;
        async Task AssertPost(string path, object? value = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var response = await client.PostAsJsonAsync(path, value, token);
            Assert.True(response.StatusCode == expected, $"{path}: {response.StatusCode}: {await response.Content.ReadAsStringAsync(token)}");
        }
        Task Seek(double time) => AssertPost("/api/v1/player/seek", new { positionSeconds = time });
        async Task Route(string mode, params string[] targets)
        {
            using var response = await client.PutAsJsonAsync("/api/v1/runtime/routes", new
            {
                routes = new[] { new { sourceId = "polled-clock", outputIds = targets, scriptId = mode == "manual" ? script : null,
                    scriptMatchMode = mode, syncOnScriptResourceChanged = false } }
            }, token);
            response.EnsureSuccessStatusCode();
        }
        async Task Quiet(Task<string?> line)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => line.WaitAsync(TimeSpan.FromMilliseconds(200), token));
        }
        const string outputs = "/api/v1/output-targets";
        await AssertPost("/api/v1/scripts", new { id = script, content }, HttpStatusCode.Created);
        await AssertPost("/api/v1/scripts/load", new { name = "global-guard", content = new
        { actions = new[] { new { at = 0, pos = 5 }, new { at = 4000, pos = 5 } } } });
        await AssertPost("/api/v1/media-sources", new { id = "polled-clock", name = "Polled clock", kind = "internal" }, HttpStatusCode.Created);
        await AssertPost(outputs, new { id = "invalid-timing", name = "Invalid", protocol = "tcp", endpoint,
            updateType = "PolledUpdate", offloadElapsedTime = true }, HttpStatusCode.BadRequest);
        foreach (var (id, min, max) in new[] { ("polled-a", .2, .8), ("polled-b", 0d, 1d) })
            await AssertPost(outputs, new { id, name = id, protocol = "tcp", endpoint, updateType = "PolledUpdate",
                tcodeAxes = new { L0 = new { minimum = min, maximum = max } }, tcodeOutputPrecision = 4 }, HttpStatusCode.Created);
        using var peerA = await listener.AcceptTcpClientAsync(token);
        using var peerB = await listener.AcceptTcpClientAsync(token);
        using var readA = new StreamReader(peerA.GetStream());
        using var readB = new StreamReader(peerB.GetStream());
        var firstA = readA.ReadLineAsync(token).AsTask();
        var firstB = readB.ReadLineAsync(token).AsTask();
        await AssertPost(outputs, new { id = "fixed", name = "Fixed", protocol = "file", endpoint = "fixed.tcode",
            offloadElapsedTime = true }, HttpStatusCode.Created);
        await Route("global", "polled-a", "polled-b", "fixed");
        await Seek(.99);
        await Quiet(firstA);
        Assert.False(firstB.IsCompleted);
        await Route("manual", "polled-a", "polled-b", "fixed");
        await Quiet(firstA); // unavailable first segment duration is not sent as I0.
        Assert.False(firstB.IsCompleted);
        await Seek(1.01);
        Assert.Equal("L07399I500", await firstA);
        Assert.Equal("L08999I500", await firstB);
        var nextB = readB.ReadLineAsync(token).AsTask();
        await AssertPost($"{outputs}/polled-a/disconnect");
        await AssertPost($"{outputs}/polled-a/connect");
        using var peerReconnect = await listener.AcceptTcpClientAsync(token);
        using var readReconnect = new StreamReader(peerReconnect.GetStream());
        var nextA = readReconnect.ReadLineAsync(token).AsTask();
        await Seek(1.10); // same segment: reconnect does not replay the previous destination.
        await Quiet(nextA);
        Assert.False(nextB.IsCompleted);
        await Seek(1.51);
        Assert.Equal("L02600I250", await nextA);
        Assert.Equal("L01000I250", await nextB);

        var afterRemoval = readReconnect.ReadLineAsync(token).AsTask();
        await Route("manual", "polled-b", "fixed");
        await Seek(1.76);
        Assert.Equal("L05000I500", await readB.ReadLineAsync(token));
        await Quiet(afterRemoval);
        var state = await client.GetFromJsonAsync<OutputTargetResponse[]>(outputs, token);
        var a = Assert.Single(state!, target => target.Id == "polled-a");
        var b = Assert.Single(state!, target => target.Id == "polled-b");
        Assert.Equal("PolledUpdate", a.UpdateType);
        Assert.Equal(1, a.Reconnects);
        Assert.Equal(2, a.SentFrames);
        Assert.Equal(3, b.SentFrames);
        Assert.Equal(0, a.FailedFrames + b.FailedFrames);
        Assert.True(Assert.Single(state!, target => target.Id == "fixed").SentFrames > 0);
        var fixedText = await File.ReadAllTextAsync(Path.Combine(temp.Path, "logs", "fixed.tcode"), token);
        Assert.Contains("L0", fixedText);
        Assert.DoesNotContain('I', fixedText);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(temp.Path, "config", "output-targets.json"), token));
        Assert.Equal("PolledUpdate", Assert.Single(saved.RootElement.EnumerateArray(), item =>
            item.GetProperty("id").GetString() == "polled-a").GetProperty("updateType").GetString());
    }

    [Fact]
    public async Task Runtime_routes_persist_one_to_many_and_reject_many_to_one()
    {
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        var previousLogs = Environment.GetEnvironmentVariable("MFP_LOGS_ROOT");
        var previousScripts = Environment.GetEnvironmentVariable("MFP_SCRIPTS_ROOT");
        using var temp = new TemporaryDirectory();
        var configRoot = Path.Combine(temp.Path, "config");
        Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", configRoot);
        Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", Path.Combine(temp.Path, "logs"));
        Environment.SetEnvironmentVariable("MFP_SCRIPTS_ROOT", Path.Combine(temp.Path, "scripts"));
        try
        {
            using var factory = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var client = factory.CreateClient();
            var upload = await client.PostAsJsonAsync("/api/v1/scripts", new
            {
                id = "route-script.funscript",
                content = "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}"
            });
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
            foreach (var sourceId in new[] { "route-source-a", "route-source-b" })
            {
                var create = await client.PostAsJsonAsync("/api/v1/media-sources", new
                {
                    id = sourceId,
                    name = sourceId,
                    kind = "internal",
                    endpoint = string.Empty,
                    enabled = false,
                    autoConnect = false
                });
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            }
            foreach (var outputId in new[] { "route-output-a", "route-output-b" })
            {
                var create = await client.PostAsJsonAsync("/api/v1/output-targets", new
                {
                    id = outputId,
                    name = outputId,
                    protocol = "file",
                    endpoint = $"{outputId}.tcode",
                    enabled = false,
                    autoConnect = false
                });
                Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            }

            var save = await client.PutAsJsonAsync("/api/v1/runtime/routes", new
            {
                routes = new[]
                {
                    new
                    {
                        sourceId = "route-source-a",
                        outputIds = new[] { "route-output-a", "route-output-b" },
                        loopEnabled = true,
                        scriptId = "route-script.funscript",
                        scriptMatchMode = "manual",
                        syncOnScriptResourceChanged = false,
                        detachedScriptAxes = new[] { "r0", "R0" }
                    }
                }
            });
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            var saved = await save.Content.ReadFromJsonAsync<JsonElement>();
            var route = Assert.Single(saved.EnumerateArray());
            Assert.True(route.GetProperty("loopEnabled").GetBoolean());
            Assert.Equal("route-script.funscript", route.GetProperty("scriptId").GetString());
            Assert.Equal("manual", route.GetProperty("scriptMatchMode").GetString());
            Assert.False(route.GetProperty("syncOnScriptResourceChanged").GetBoolean());
            Assert.Equal("R0", Assert.Single(route.GetProperty("detachedScriptAxes").EnumerateArray()).GetString());
            Assert.Equal(2, route.GetProperty("outputIds").GetArrayLength());
            using (var savedFile = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(configRoot, "runtime-routes.json"))))
                Assert.False(savedFile.RootElement[0].GetProperty("syncOnScriptResourceChanged").GetBoolean());

            var invalidDetach = await client.PutAsJsonAsync("/api/v1/runtime/routes", new
            {
                routes = new[] { new { sourceId = "route-source-a", outputIds = new[] { "route-output-a" },
                    scriptId = "route-script.funscript", scriptMatchMode = "manual", detachedScriptAxes = new[] { "R99" } } }
            });
            Assert.Equal(HttpStatusCode.Conflict, invalidDetach.StatusCode);

            var missingScript = await client.PutAsJsonAsync("/api/v1/runtime/routes", new
            {
                routes = new[]
                {
                    new { sourceId = "route-source-a", outputIds = new[] { "route-output-a" }, scriptId = "missing.funscript", scriptMatchMode = "manual" }
                }
            });
            Assert.Equal(HttpStatusCode.Conflict, missingScript.StatusCode);

            var conflict = await client.PutAsJsonAsync("/api/v1/runtime/routes", new
            {
                routes = new object[]
                {
                    new { sourceId = "route-source-a", outputIds = new[] { "route-output-a" } },
                    new { sourceId = "route-source-b", outputIds = new[] { "route-output-a" } }
                }
            });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

            Assert.Equal(HttpStatusCode.NoContent,
                (await client.DeleteAsync("/api/v1/output-targets/route-output-b")).StatusCode);
            var afterOutputDelete = await client.GetFromJsonAsync<JsonElement>("/api/v1/runtime/routes");
            Assert.False(afterOutputDelete[0].GetProperty("syncOnScriptResourceChanged").GetBoolean());
            Assert.Equal(new[] { "route-output-a" }, afterOutputDelete[0].GetProperty("outputIds")
                .EnumerateArray().Select(item => item.GetString()).ToArray());

            Assert.Equal(HttpStatusCode.NoContent,
                (await client.DeleteAsync("/api/v1/media-sources/route-source-a")).StatusCode);
            Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/api/v1/runtime/routes"))
                .EnumerateArray());

            await client.DeleteAsync("/api/v1/media-sources/route-source-b");
            await client.DeleteAsync("/api/v1/output-targets/route-output-a");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
            Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", previousLogs);
            Environment.SetEnvironmentVariable("MFP_SCRIPTS_ROOT", previousScripts);
        }
    }

    [Fact]
    public void Runtime_script_evaluator_uses_the_source_clock_position()
    {
        using var temp = new TemporaryDirectory();
        var catalog = new ScriptCatalog(Path.Combine(temp.Path, "scripts"));
        Assert.True(catalog.TryWrite("source-script.funscript",
            "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}",
            overwrite: false, out _, out _, out _));
        var evaluator = new RuntimeScriptEvaluator(catalog,
            NullLogger<RuntimeScriptEvaluator>.Instance);

        // Isolate the media-clock assertion from the production PCHIP default.
        var axes = new Dictionary<string, AxisConfiguration>
        {
            ["L0"] = new("L0", Interpolation: InterpolationType.Linear)
        };
        Assert.True(evaluator.TryEvaluate("source-script.funscript", TimeSpan.FromSeconds(0.25), axes, out var first));
        Assert.True(evaluator.TryEvaluate("source-script.funscript", TimeSpan.FromSeconds(0.75), axes, out var second));

        Assert.InRange(first.Values["L0"], 0.249, 0.251);
        Assert.InRange(second.Values["L0"], 0.749, 0.751);
    }

    [Fact]
    public void Runtime_script_matcher_supports_exact_and_fuzzy_file_names()
    {
        using var temp = new TemporaryDirectory();
        var catalog = new ScriptCatalog(Path.Combine(temp.Path, "scripts"));
        Assert.True(catalog.TryWrite("Studio Session 04.funscript",
            "{\"actions\":[{\"at\":0,\"pos\":50}]}", overwrite: false,
            out _, out _, out _));
        Assert.True(catalog.TryWrite("Calibration Sweep.funscript",
            "{\"actions\":[{\"at\":0,\"pos\":50}]}", overwrite: false,
            out _, out _, out _));
        var matcher = new RuntimeScriptMatcher(catalog);

        Assert.Equal("Studio Session 04.funscript",
            matcher.Match("/media/Studio Session 04.mp4", fuzzy: false));
        Assert.Null(matcher.Match("/media/Calibrtion Sweep.mkv", fuzzy: false));
        Assert.Equal("Calibration Sweep.funscript",
            matcher.Match("/media/Calibrtion Sweep.mkv", fuzzy: true));
    }

    [Fact]
    public void Script_catalog_lists_subfolders_searches_and_manages_folders()
    {
        using var temp = new TemporaryDirectory();
        var catalog = new ScriptCatalog(Path.Combine(temp.Path, "scripts"));
        Assert.True(catalog.TryCreateFolder("projects/2025", out var created, out _));
        Assert.Equal("projects/2025", created);
        Assert.True(catalog.TryWrite("projects/2025/session-a.funscript",
            "{\"actions\":[{\"at\":0,\"pos\":50}]}", overwrite: false,
            out _, out _, out _));
        Assert.True(catalog.TryWrite("top.funscript",
            "{\"actions\":[{\"at\":0,\"pos\":50}]}", overwrite: false,
            out _, out _, out _));

        var all = catalog.List();
        Assert.Contains(all, d => d.Id == "top.funscript");
        Assert.Contains(all, d => d.Id == "projects/2025/session-a.funscript");

        var search = catalog.Search("session");
        Assert.Single(search);
        Assert.Equal("projects/2025/session-a.funscript", search[0].Id);

        Assert.Contains("projects/2025", catalog.ListFolders());
        Assert.True(catalog.TryRead("projects/2025/session-a.funscript", out var read));
        Assert.Equal("projects/2025/session-a.funscript", read!.Script.Id);

        Assert.True(catalog.TryDeleteFolder("projects", out _));
        Assert.DoesNotContain(catalog.List(), d => d.Id.StartsWith("projects/"));
    }

    [Fact]
    public async Task Runtime_route_exact_mode_uses_the_connected_source_file_name()
    {
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        var catalog = new ScriptCatalog(Path.Combine(temp.Path, "scripts"));
        Assert.True(catalog.TryWrite("remote.funscript",
            "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}",
            overwrite: false, out _, out _, out _));
        using var engine = new MultiFunPlayer.Application.HeadlessPlayerEngine();
        await using var sources = new MediaSourceRegistry(storage,
            NullLogger<MediaSourceRegistry>.Instance, networkFactory: new StubNetworkFactory());
        await using var outputs = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance);
        await sources.StartAsync(CancellationToken.None);
        await outputs.StartAsync(CancellationToken.None);
        Assert.Equal(MediaSourceOperationStatus.Success, (await sources.CreateAsync(
            new MediaSourceDefinition("matched-source", "Matched source", "vlc",
                "http://media.example.local", DeviceId: "remote-player"))).Status);
        Assert.Equal(OutputTargetOperationStatus.Success, (await outputs.CreateAsync(
            new OutputTargetDefinition("matched-output", "Matched output", "file",
                "matched.tcode", Enabled: false, AutoConnect: false))).Status);
        var matcher = new RuntimeScriptMatcher(catalog);
        await using var routes = new RuntimeRoutingRegistry(storage, sources, outputs, catalog,
            matcher, NullLogger<RuntimeRoutingRegistry>.Instance);
        await routes.StartAsync(CancellationToken.None);

        var saved = await routes.SetAsync([
            new RuntimeSourceRouteDefinition("matched-source", ["matched-output"],
                ScriptMatchMode: "exact")]);

        Assert.Equal(RuntimeRoutingOperationStatus.Success, saved.Status);
        var route = Assert.Single(saved.Routes!);
        Assert.Equal("remote.funscript", route.ScriptId);
        Assert.Equal("exact", route.ScriptMatchMode);
    }

    [Fact]
    public async Task Internal_routed_short_seek_uses_sync_instead_of_jumping_to_the_new_value()
    {
        DeviceAxis.InitializeDefaults();
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        var catalog = new ScriptCatalog(Path.Combine(temp.Path, "scripts"));
        Assert.True(catalog.TryWrite("step.funscript",
            """{"actions":[{"at":0,"pos":20},{"at":510,"pos":20},{"at":540,"pos":80},{"at":1000,"pos":80}]}""",
            overwrite: false, out _, out _, out _));
        using var engine = new HeadlessPlayerEngine();
        engine.SetAxisConfiguration(new AxisConfiguration("L0", Interpolation: InterpolationType.Linear));
        engine.Seek(TimeSpan.FromSeconds(0.5));
        await using var sources = new MediaSourceRegistry(storage, NullLogger<MediaSourceRegistry>.Instance);
        await using var outputs = new OutputTargetRegistry(storage, engine, NullLogger<OutputTargetRegistry>.Instance);
        await sources.StartAsync(CancellationToken.None);
        await outputs.StartAsync(CancellationToken.None);
        Assert.Equal(MediaSourceOperationStatus.Success, (await sources.CreateAsync(
            new MediaSourceDefinition("internal", "Clock", "internal", ""))).Status);
        Assert.Equal(OutputTargetOperationStatus.Success, (await outputs.CreateAsync(
            new OutputTargetDefinition("wire", "File wire", "file", "wire.tcode"))).Status);
        await using var routes = new RuntimeRoutingRegistry(storage, sources, outputs, catalog,
            new RuntimeScriptMatcher(catalog), NullLogger<RuntimeRoutingRegistry>.Instance);
        await routes.StartAsync(CancellationToken.None);
        Assert.Equal(RuntimeRoutingOperationStatus.Success, (await routes.SetAsync([
            new RuntimeSourceRouteDefinition("internal", ["wire"], ScriptId: "step.funscript", ScriptMatchMode: "manual")])).Status);
        using var ticker = new RuntimeRouteTicker(routes, sources, outputs, engine,
            new RuntimeScriptEvaluator(catalog, NullLogger<RuntimeScriptEvaluator>.Instance),
            new ConfigurationBuilder().Build(), NullLogger<RuntimeRouteTicker>.Instance);
        var output = Path.Combine(storage.LogsRoot, "wire.tcode");
        async Task<string[]> WaitForLines(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (true)
            {
                var contents = await File.ReadAllTextAsync(output, timeout.Token);
                var lines = contents.Split('\n').SkipLast(1).ToArray();
                if (lines.Length >= count) return lines;
                await Task.Delay(5, timeout.Token);
            }
        }

        await ticker.StartAsync(CancellationToken.None);
        try
        {
            var before = await WaitForLines(1);
            Assert.StartsWith("L02000", before[0]);
            var revision = engine.Current.SeekRevision;
            engine.Seek(TimeSpan.FromSeconds(0.55));
            Assert.Equal(revision + 1, engine.Current.SeekRevision);
            var after = await WaitForLines(before.Length + 1);
            // First post-seek frame is close to 20%; without the explicit seek it jumps to 80%.
            Assert.StartsWith("L02", after[before.Length]);
            Assert.DoesNotContain(after, line => line.StartsWith("L08000", StringComparison.Ordinal));
        }
        finally
        {
            await ticker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Runtime_route_automatically_rematches_script_when_media_path_changes()
    {
        StubNetworkHandler.VlcUri = "file:///media/remote.mp4";
        using var temp = new TemporaryDirectory();
        var storage = new StorageOptions
        {
            ConfigRoot = Path.Combine(temp.Path, "config"),
            LogsRoot = Path.Combine(temp.Path, "logs")
        };
        var catalog = new ScriptCatalog(Path.Combine(temp.Path, "scripts"));
        Assert.True(catalog.TryWrite("remote.funscript",
            "{\"actions\":[{\"at\":0,\"pos\":0}]}", overwrite: false, out _, out _, out _));
        Assert.True(catalog.TryWrite("next_movie.funscript",
            "{\"actions\":[{\"at\":0,\"pos\":0}]}", overwrite: false, out _, out _, out _));
        using var engine = new MultiFunPlayer.Application.HeadlessPlayerEngine();
        await using var sources = new MediaSourceRegistry(storage,
            NullLogger<MediaSourceRegistry>.Instance, networkFactory: new StubNetworkFactory());
        await using var outputs = new OutputTargetRegistry(storage, engine,
            NullLogger<OutputTargetRegistry>.Instance);
        await sources.StartAsync(CancellationToken.None);
        await outputs.StartAsync(CancellationToken.None);
        Assert.Equal(MediaSourceOperationStatus.Success, (await sources.CreateAsync(
            new MediaSourceDefinition("matched-source", "Matched source", "vlc",
                "http://media.example.local", DeviceId: "remote-player"))).Status);
        Assert.Equal(OutputTargetOperationStatus.Success, (await outputs.CreateAsync(
            new OutputTargetDefinition("matched-output", "Matched output", "file",
                "matched.tcode", Enabled: false, AutoConnect: false))).Status);
        var matcher = new RuntimeScriptMatcher(catalog);
        await using var routes = new RuntimeRoutingRegistry(storage, sources, outputs, catalog,
            matcher, NullLogger<RuntimeRoutingRegistry>.Instance);
        await routes.StartAsync(CancellationToken.None);

        var saved = await routes.SetAsync([
            new RuntimeSourceRouteDefinition("matched-source", ["matched-output"],
                ScriptMatchMode: "exact")]);
        Assert.Equal("remote.funscript", Assert.Single(saved.Routes!).ScriptId);

        var evaluator = new RuntimeScriptEvaluator(catalog, NullLogger<RuntimeScriptEvaluator>.Instance);
        using var ticker = new RuntimeRouteTicker(routes, sources, outputs, engine, evaluator,
            new ConfigurationBuilder().Build(), NullLogger<RuntimeRouteTicker>.Instance);
        await ticker.StartAsync(CancellationToken.None);
        try
        {
            StubNetworkHandler.VlcPlaylistId = 8;
            StubNetworkHandler.VlcUri = "file:///media/next_movie.mp4";
            for (var attempt = 0; attempt < 40 && routes.List()[0].ScriptId != "next_movie.funscript"; attempt++)
                await Task.Delay(50);

            Assert.Equal("next_movie.funscript", routes.List()[0].ScriptId);
        }
        finally
        {
            await ticker.StopAsync(CancellationToken.None);
            StubNetworkHandler.VlcPlaylistId = 7;
            StubNetworkHandler.VlcUri = "file:///media/remote.mp4";
        }
    }

    [Fact]
    public async Task Device_axes_pose_publishes_to_connected_targets()
    {
        using var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/device-axes/pose", new
        {
            Axes = new Dictionary<string, double> { ["L0"] = 0.25 },
            IntervalMilliseconds = 50
        });
        Assert.True(response.IsSuccessStatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("sent", out _));
    }

    [Fact]
    public async Task Environment_tick_rate_overrides_configuration_section()
    {
        var previous = Environment.GetEnvironmentVariable("MFP_TICK_HZ");
        try
        {
            Environment.SetEnvironmentVariable("MFP_TICK_HZ", "7");
            using var client = _factory.CreateClient();
            var capabilities = await client.GetFromJsonAsync<JsonElement>("/api/v1/capabilities");
            Assert.Equal(7, capabilities.GetProperty("tickHz").GetInt32());
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_TICK_HZ", previous);
        }
    }

    [Fact]
    public void Auth_token_store_persists_only_a_hash_and_rejects_repairing()
    {
        var previousPairing = Environment.GetEnvironmentVariable("MFP_PAIRING_TOKEN");
        var previousAuth = Environment.GetEnvironmentVariable("MFP_AUTH_TOKEN");
        var root = Path.Combine(Path.GetTempPath(), "mfp-auth-" + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable("MFP_PAIRING_TOKEN", "pairing-token");
            Environment.SetEnvironmentVariable("MFP_AUTH_TOKEN", null);
            var options = new MultiFunPlayer.Infrastructure.Storage.StorageOptions { ConfigRoot = root };
            var store = new AuthTokenStore(options);

            Assert.Equal(PairingResult.Paired, store.TryPair("pairing-token", "a-new-token-that-is-long"));
            Assert.True(store.Validate("a-new-token-that-is-long"));
            Assert.False(store.Validate("pairing-token"));
            Assert.Equal(PairingResult.AlreadyConfigured, store.TryPair("pairing-token", "another-token-that-is-long"));
            var persisted = File.ReadAllText(Path.Combine(root, "auth-token.json"));
            Assert.DoesNotContain("a-new-token-that-is-long", persisted, StringComparison.Ordinal);
            Assert.True(new AuthTokenStore(options).Validate("a-new-token-that-is-long"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_PAIRING_TOKEN", previousPairing);
            Environment.SetEnvironmentVariable("MFP_AUTH_TOKEN", previousAuth);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OpenApi_document_describes_versioned_surface()
    {
        using var client = _factory.CreateClient();
        var document = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");

        Assert.Equal("3.0.3", document.GetProperty("openapi").GetString());
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/status", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/adapters", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/discovery/media-servers", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/discovery/buttplug-devices", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/settings", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/configuration/migration", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/scripts", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/output-targets", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/output-targets/test", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/output-targets/{id}/test", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/output-targets/{id}", out _));
        var outputList = document.GetProperty("paths").GetProperty("/api/v1/output-targets").GetProperty("get");
        Assert.Equal("#/components/schemas/OutputTargetList", outputList
            .GetProperty("responses").GetProperty("200")
            .GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("$ref").GetString());
        var outputSchema = document.GetProperty("components").GetProperty("schemas")
            .GetProperty("OutputTarget");
        var outputListSchema = document.GetProperty("components").GetProperty("schemas")
            .GetProperty("OutputTargetList");
        Assert.Equal("array", outputListSchema.GetProperty("type").GetString());
        Assert.Equal("#/components/schemas/OutputTarget", outputListSchema
            .GetProperty("items").GetProperty("$ref").GetString());
        Assert.True(outputSchema.GetProperty("properties").TryGetProperty("coalescedFrames", out _));
        Assert.True(outputSchema.GetProperty("properties").TryGetProperty("droppedFrames", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media-sources", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media-sources/test", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media-sources/{id}/test", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media-sources/{id}", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media-sources/{id}/play", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media-sources/{id}/pause", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media-sources/{id}/seek", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/media-sources/{id}/speed", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/runtime/routes", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/logs", out _));
        Assert.True(document.GetProperty("paths").TryGetProperty("/api/v1/logs/file", out _));
        Assert.True(document.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("bearerAuth", out _));
    }

    [Fact]
    public async Task Load_play_pause_seek_and_axes_are_operational()
    {
        using var client = _factory.CreateClient();
        using var content = new StringContent(
            "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}" , Encoding.UTF8, "application/json");
        var load = await client.PostAsync("/api/v1/scripts/load", new StringContent(
            "{\"name\":\"test.funscript\",\"content\":{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}}",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, load.StatusCode);

        var play = await client.PostAsync("/api/v1/player/play", null);
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);
        var pause = await client.PostAsync("/api/v1/player/pause", null);
        Assert.Equal(HttpStatusCode.OK, pause.StatusCode);
        var seek = await client.PostAsJsonAsync("/api/v1/player/seek", new { positionSeconds = 0.5 });
        Assert.Equal(HttpStatusCode.OK, seek.StatusCode);
        var axes = await client.GetAsync("/api/v1/axes");
        Assert.Equal(HttpStatusCode.OK, axes.StatusCode);
        Assert.Contains("default", await axes.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Multi_axis_funscript_uses_portable_default_axis_catalog()
    {
        using var client = _factory.CreateClient();
        var load = await client.PostAsync("/api/v1/scripts/load", new StringContent(
            "{\"name\":\"multi.funscript\",\"content\":{\"actions\":[{\"at\":0,\"pos\":25}],\"axes\":[{\"id\":\"R2\",\"actions\":[{\"at\":1000,\"pos\":75}]}]}}",
            Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, load.StatusCode);
        var status = await load.Content.ReadFromJsonAsync<JsonElement>();
        var axes = status.GetProperty("axes");
        Assert.True(axes.TryGetProperty("L0", out _));
        Assert.True(axes.TryGetProperty("R2", out _));
    }

    [Fact]
    public async Task Axis_motion_policies_round_trip_and_reject_invalid_configuration()
    {
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        using var temp = new TemporaryDirectory();
        Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", Path.Combine(temp.Path, "config"));
        try
        {
            using (var factory = new WebApplicationFactory<MultiFunPlayer.Server.Program>())
            using (var client = factory.CreateClient())
            {
                var good = new { axis = "R0", smartLimitInputAxis = " l0 ", smartLimitMode = "Speed",
                    autoHomeEnabled = true, autoHomeInsideScript = true, autoHomeDelay = .1,
                    autoHomeDuration = .2, autoHomeTarget = .25, smartLimitTarget = 0.37, smartLimitPoints = new[] { new { x = 12.5, y = 97 }, new { x = 72.5, y = 4 } } };
                using var response = await client.PutAsJsonAsync("/api/v1/device-axes/R0", good);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var unknown = await client.PutAsJsonAsync("/api/v1/device-axes/R0",
                    new { smartLimitInputAxis = "R99" });
                Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
                using var invalid = await client.PutAsJsonAsync("/api/v1/device-axes/R0",
                    new { smartLimitPoints = good.smartLimitPoints.Reverse() });
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            }
            using var restarted = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var restartedClient = restarted.CreateClient();
            var axes = await restartedClient.GetFromJsonAsync<JsonElement>("/api/v1/device-axes");
            var r0 = axes.EnumerateArray().Single(axis => axis.GetProperty("axis").GetString() == "R0");
            Assert.True(r0.GetProperty("autoHomeEnabled").GetBoolean());
            Assert.True(r0.GetProperty("autoHomeInsideScript").GetBoolean());
            Assert.Equal(.25, r0.GetProperty("autoHomeTarget").GetDouble());
            Assert.Equal("L0", r0.GetProperty("smartLimitInputAxis").GetString());
            Assert.Equal("Speed", r0.GetProperty("smartLimitMode").GetString());
            Assert.Equal(0.37, r0.GetProperty("smartLimitTarget").GetDouble(), precision: 10);
            Assert.Equal(12.5, r0.GetProperty("smartLimitPoints")[0].GetProperty("x").GetDouble());
            Assert.Equal(4, r0.GetProperty("smartLimitPoints")[1].GetProperty("y").GetInt32());
            using var cleared = await restartedClient.PutAsJsonAsync("/api/v1/device-axes/R0",
                new { smartLimitInputAxis = "", smartLimitPoints = Array.Empty<object>() });
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
            var state = await cleared.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, state.GetProperty("smartLimitInputAxis").ValueKind);
            Assert.Equal(0, state.GetProperty("smartLimitPoints").GetArrayLength());
            Assert.True(state.GetProperty("autoHomeInsideScript").GetBoolean());
            using var insideDisabled = await restartedClient.PutAsJsonAsync("/api/v1/device-axes/R0",
                new { autoHomeInsideScript = false });
            Assert.Equal(HttpStatusCode.OK, insideDisabled.StatusCode);
            var newState = await insideDisabled.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(newState.GetProperty("autoHomeEnabled").GetBoolean());
            Assert.False(newState.GetProperty("autoHomeInsideScript").GetBoolean());
            Assert.Equal(.25, newState.GetProperty("autoHomeTarget").GetDouble());
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
        }
    }

    [Fact]
    public async Task Device_axis_settings_are_persisted_and_change_script_output()
    {
        var previousConfig = Environment.GetEnvironmentVariable("MFP_CONFIG_ROOT");
        var previousScripts = Environment.GetEnvironmentVariable("MFP_SCRIPTS_ROOT");
        using var temp = new TemporaryDirectory();
        Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", Path.Combine(temp.Path, "config"));
        Environment.SetEnvironmentVariable("MFP_SCRIPTS_ROOT", Path.Combine(temp.Path, "scripts"));
        try
        {
            using var factory = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var client = factory.CreateClient();
            var defaults = await client.GetFromJsonAsync<JsonElement>("/api/v1/device-axes");
            Assert.Equal(11, defaults.GetArrayLength());
            var axes = defaults.EnumerateArray().Select(axis => new
            {
                axis = axis.GetProperty("axis").GetString(),
                minimum = axis.GetProperty("axis").GetString() == "L0" ? 0.2 : 0,
                maximum = axis.GetProperty("axis").GetString() == "L0" ? 0.6 : 1,
                inverted = axis.GetProperty("axis").GetString() == "L0",
                interpolation = "Linear",
                limitEnabled = axis.GetProperty("axis").GetString() == "L0",
                limitMinimum = axis.GetProperty("axis").GetString() == "L0" ? 0.3 : 0,
                limitMaximum = axis.GetProperty("axis").GetString() == "L0" ? 0.8 : 1,
                maximumTravel = axis.GetProperty("axis").GetString() == "L0" ? 120.0 : (double?)null
            }).ToArray();
            var update = await client.PutAsJsonAsync("/api/v1/device-axes", new { axes });
            Assert.Equal(HttpStatusCode.OK, update.StatusCode);
            var updatedAxes = await update.Content.ReadFromJsonAsync<JsonElement>();
            var configured = updatedAxes.EnumerateArray().Single(axis =>
                axis.GetProperty("axis").GetString() == "L0");
            Assert.Equal("L0", configured.GetProperty("axis").GetString());
            Assert.Equal(0.2, configured.GetProperty("minimum").GetDouble(), precision: 10);
            Assert.True(configured.GetProperty("inverted").GetBoolean());
            Assert.Equal(120, configured.GetProperty("maximumTravel").GetDouble(), precision: 10);

            var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/device-axes");
            Assert.Equal(11, list.GetArrayLength());
            Assert.Contains(list.EnumerateArray(), item => item.GetProperty("axis").GetString() == "L0");
            var persistedPath = Path.Combine(temp.Path, "config", "device-axis-settings.json");
            Assert.True(File.Exists(persistedPath));
            using (var persisted = JsonDocument.Parse(await File.ReadAllTextAsync(persistedPath)))
                Assert.Equal(11, persisted.RootElement.GetProperty("axes").GetArrayLength());

            var load = await client.PostAsync("/api/v1/scripts/load", new StringContent(
                "{\"name\":\"axis.funscript\",\"axis\":\"L0\",\"content\":{\"actions\":[{\"at\":0,\"pos\":25},{\"at\":1000,\"pos\":75}]}}",
                Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, load.StatusCode);
            var status = await load.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(0.5, status.GetProperty("axes").GetProperty("L0").GetDouble(), precision: 10);

            var delete = await client.DeleteAsync("/api/v1/device-axes/L0");
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
            var reset = await client.GetFromJsonAsync<JsonElement>("/api/v1/device-axes");
            var resetL0 = reset.EnumerateArray().Single(axis =>
                axis.GetProperty("axis").GetString() == "L0");
            Assert.Equal(0, resetL0.GetProperty("minimum").GetDouble());
            Assert.Equal(1, resetL0.GetProperty("maximum").GetDouble());
            Assert.False(resetL0.GetProperty("inverted").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_CONFIG_ROOT", previousConfig);
            Environment.SetEnvironmentVariable("MFP_SCRIPTS_ROOT", previousScripts);
        }
    }

    [Fact]
    public async Task Device_axis_batch_rejects_incomplete_fixed_axis_set()
    {
        using var client = _factory.CreateClient();
        var update = await client.PutAsJsonAsync("/api/v1/device-axes", new
        {
            axes = new[]
            {
                new
                {
                    axis = "L0",
                    minimum = 0,
                    maximum = 1,
                    inverted = false,
                    interpolation = "Linear",
                    limitEnabled = false,
                    limitMinimum = 0,
                    limitMaximum = 1
                }
            }
        });

        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        var problem = await update.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_device_axes", problem.GetProperty("code").GetString());

        var unknown = await client.PutAsJsonAsync("/api/v1/device-axes/L9", new
        {
            axis = "L9",
            minimum = 0,
            maximum = 1,
            interpolation = "Linear",
            limitMinimum = 0,
            limitMaximum = 1
        });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task Token_auth_keeps_health_public_and_protects_api()
    {
        var previous = Environment.GetEnvironmentVariable("MFP_AUTH_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("MFP_AUTH_TOKEN", "test-only-token");
            using var client = _factory.CreateClient();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/status")).StatusCode);
            client.DefaultRequestHeaders.Add("X-MFP-Token", "test-only-token");
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/status")).StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_AUTH_TOKEN", previous);
        }
    }

    [Fact]
    public async Task Logs_are_bounded_structured_and_redacted()
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<MultiFunPlayer.Server.RuntimeLogStore>();
        store.Add(LogLevel.Warning, "test.component", new EventId(42, "Test"),
            "request token=plain-secret Bearer bearer-secret", new Dictionary<string, object?>
            {
                ["Authorization"] = "Bearer property-secret",
                ["port"] = 1234
            });

        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/v1/logs?limit=10");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("plain-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("bearer-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("property-secret", json, StringComparison.Ordinal);
        Assert.Contains("test.component", json, StringComparison.Ordinal);
        Assert.Contains("42", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Persisted_logs_are_redacted_and_downloadable()
    {
        var previousLogs = Environment.GetEnvironmentVariable("MFP_LOGS_ROOT");
        using var temp = new TemporaryDirectory();
        Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", temp.Path);
        try
        {
            using var factory = new WebApplicationFactory<MultiFunPlayer.Server.Program>();
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<RuntimeLogStore>();
            store.Add(LogLevel.Warning, "persisted.test", new EventId(91),
                "token=private-value", new Dictionary<string, object?>
                {
                    ["password"] = "another-secret"
                });

            using var client = factory.CreateClient();
            var response = await client.GetAsync("/api/v1/logs/file");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();
            Assert.Contains("persisted.test", content, StringComparison.Ordinal);
            Assert.DoesNotContain("private-value", content, StringComparison.Ordinal);
            Assert.DoesNotContain("another-secret", content, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", content, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MFP_LOGS_ROOT", previousLogs);
        }
    }

    [Fact]
    public void Runtime_log_store_evicts_oldest_entries_at_capacity()
    {
        using var scope = _factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<MultiFunPlayer.Server.RuntimeLogStore>();
        for (var index = 0; index < store.Capacity + 3; index++)
            store.Add(LogLevel.Information, "test.retention", new EventId(index), $"entry {index}");

        Assert.Equal(store.Capacity, store.Count);
        Assert.True(store.DroppedCount > 0);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mfp-server-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            for (var attempt = 0; attempt < 8 && Directory.Exists(Path); attempt++)
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                }
                catch (IOException) when (attempt < 7)
                {
                    Thread.Sleep(25);
                }
                catch (UnauthorizedAccessException) when (attempt < 7)
                {
                    Thread.Sleep(25);
                }
            }
        }
    }

    private sealed class HandyRegistryHandler(List<string> paths) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath.Split("/api/handy/v2/",
                StringSplitOptions.None).LastOrDefault() ?? string.Empty;
            paths.Add("/" + path.Trim('/'));
            var body = path switch
            {
                "connected" => "{\"connected\":true}",
                "info" => "{\"fwStatus\":0}",
                "mode" => "{\"result\":0}",
                "servertime" => "{\"serverTime\":1}",
                _ => "{\"result\":0}"
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StubNetworkFactory : INetworkMediaSourceAdapterFactory
    {
        public NetworkMediaSourceAdapter Create(NetworkMediaSourceKind kind, Uri endpoint,
            string? token, string? deviceId = null, HttpMessageHandler? handler = null)
            => new(kind, endpoint, token, deviceId, new StubNetworkHandler(kind),
                new NetworkMediaSourceAdapterOptions
                {
                    PollInterval = TimeSpan.FromMilliseconds(100),
                    ConnectTimeout = TimeSpan.FromSeconds(1),
                    RequestTimeout = TimeSpan.FromSeconds(1)
                });
    }

    private sealed class StubNetworkHandler : HttpMessageHandler
    {
        private readonly NetworkMediaSourceKind _kind;
        public static long VlcPlaylistId { get; set; } = 7;
        public static string VlcUri { get; set; } = "file:///media/remote.mp4";

        public StubNetworkHandler(NetworkMediaSourceKind kind) => _kind = kind;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath;
            var body = _kind switch
            {
                NetworkMediaSourceKind.Vlc => path switch
                {
                    "/requests/status.json" => $"{{\"apiversion\":4,\"state\":\"playing\",\"currentplid\":{VlcPlaylistId},\"length\":12,\"time\":2.5,\"rate\":1}}",
                    "/requests/playlist.json" => $"{{\"children\":[{{\"type\":\"leaf\",\"current\":\"current\",\"uri\":\"{VlcUri}\"}}]}}",
                    _ => "{}"
                },
                NetworkMediaSourceKind.Mpc => path switch
                {
                    "/" => "<html>MPC-HC</html>",
                    "/variables.html" => "<html><p id=\"state\">2</p><p id=\"filepath\">/media/remote.mp4</p><p id=\"duration\">12000</p><p id=\"position\">2500</p><p id=\"playbackrate\">1</p></html>",
                    _ => "{}"
                },
                _ => path switch
                {
                    "/System/Ping" => "{}",
                    "/Sessions" => "[{\"Id\":\"session-1\",\"DeviceId\":\"browser-1\",\"PlayState\":{\"PositionTicks\":25000000,\"IsPaused\":false},\"NowPlayingItem\":{\"Id\":\"item-1\",\"Path\":\"/media/remote.mp4\",\"RunTimeTicks\":120000000}}]",
                    _ => "{}"
                }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
