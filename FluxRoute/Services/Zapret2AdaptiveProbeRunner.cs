using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluxRoute.Core.Models;
using FluxRoute.Core.Services;
using Microsoft.Extensions.Logging;

namespace FluxRoute.Services;

/// <summary>
/// Выполняет изолированные HTTPS-пробы YouTube через отдельный winws2 и выделенные TCP source ports.
/// </summary>
public sealed partial class Zapret2AdaptiveProbeRunner : IZapret2AdaptiveProbeRunner
{
    private const int MaximumPageBytes = 2 * 1024 * 1024;
    private const int MaximumPlayerResponseBytes = 2 * 1024 * 1024;
    private const int VideoRangeBytes = 512 * 1024;
    private static readonly JsonSerializerOptions ProbeJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly ILogger<Zapret2AdaptiveProbeRunner> _logger;
    private readonly IZapret2ProcessHost _zapret2ProcessHost;
    private readonly object _bundleGate = new();
    private EngineBundle? _cachedBundle;

    public Zapret2AdaptiveProbeRunner(
        ILogger<Zapret2AdaptiveProbeRunner> logger,
        IZapret2ProcessHost zapret2ProcessHost)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _zapret2ProcessHost = zapret2ProcessHost ?? throw new ArgumentNullException(nameof(zapret2ProcessHost));
    }

    public Task ValidateEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNoCompetingEngine();
        _ = FindBundle(forceRefresh: true);
        return Task.CompletedTask;
    }

    public async Task<int> ResolveActiveInterfaceIndexAsync(CancellationToken cancellationToken = default)
    {
        const string script = @"
$ErrorActionPreference = 'Stop'
$route = Get-NetRoute -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction Stop |
    ForEach-Object {
        $interface = Get-NetIPInterface -InterfaceIndex $_.InterfaceIndex -AddressFamily IPv4 -ErrorAction Stop |
            Select-Object -First 1
        [pscustomobject]@{
            Route = $_
            EffectiveMetric = [int]$_.RouteMetric + [int]$interface.InterfaceMetric
        }
    } |
    Sort-Object EffectiveMetric |
    Select-Object -First 1 -ExpandProperty Route
if ($null -eq $route) {
    throw 'Не найден маршрут IPv4 по умолчанию.'
}
$adapter = Get-NetAdapter -InterfaceIndex $route.InterfaceIndex -ErrorAction Stop
if ($adapter.Status -ne 'Up' -or -not $adapter.HardwareInterface) {
    throw ""Маршрут по умолчанию проходит через виртуальный/VPN/TUN-адаптер '$($adapter.Name)'. Отключите VPN/TUN для безопасного тестирования на физическом интерфейсе.""
}
$address = Get-NetIPAddress -InterfaceIndex $route.InterfaceIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
    Where-Object { $_.AddressState -eq 'Preferred' -and $_.IPAddress -notlike '169.254.*' -and -not $_.SkipAsSource } |
    Select-Object -First 1
if ($null -eq $address) {
    throw ""На физическом адаптере '$($adapter.Name)' нет пригодного IPv4-адреса.""
}
[int]$adapter.ifIndex
";

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "-NoLogo",
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-Command",
                    script
                }
            }
        };

        if (!process.Start())
            throw new InvalidOperationException("Не удалось запустить PowerShell для определения сетевого адаптера.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopAuxiliaryProcessAsync(process, "определения физического интерфейса").ConfigureAwait(false);
            await DrainProcessOutputAsync(stdoutTask, stderrTask).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
                throw;

            throw new TimeoutException("Определение физического интерфейса через PowerShell превысило 15 секунд.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                "Не удалось определить активный физический интерфейс: " + LimitText(stderr, 600));

        var line = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .LastOrDefault(value => int.TryParse(value, out _));

        if (!int.TryParse(line, out var interfaceIndex) || interfaceIndex <= 0)
            throw new InvalidOperationException("PowerShell не вернул корректный ifIndex сетевого адаптера.");

        _logger.LogInformation("Для изолированных YouTube-проб выбран физический интерфейс ifIndex={InterfaceIndex}.",
            interfaceIndex);
        return interfaceIndex;
    }

    public async Task<bool> AreTcpTimestampsEnabledAsync(CancellationToken cancellationToken = default)
    {
        const string script = @"
$ErrorActionPreference = 'Stop'
$setting = Get-NetTCPSetting -SettingName Internet -ErrorAction Stop | Select-Object -First 1
if ($null -ne $setting -and $null -ne $setting.PSObject.Properties['Timestamps']) {
    [string]$setting.Timestamps
    exit 0
}
throw 'Параметр TCP timestamps недоступен.'
";

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    ArgumentList =
                    {
                        "-NoLogo", "-NoProfile", "-NonInteractive",
                        "-ExecutionPolicy", "Bypass", "-Command", script
                    }
                }
            };

            if (!process.Start())
                return false;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await StopAuxiliaryProcessAsync(process, "проверки TCP timestamps").ConfigureAwait(false);
                await DrainProcessOutputAsync(stdoutTask, stderrTask).ConfigureAwait(false);

                if (cancellationToken.IsCancellationRequested)
                    throw;

                throw new TimeoutException("Проверка TCP timestamps через PowerShell превысила 10 секунд.");
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                _logger.LogWarning("Не удалось определить TCP timestamps: {Reason}", LimitText(stderr, 500));
                return false;
            }

            return stdout.Contains("Allowed", StringComparison.OrdinalIgnoreCase)
                || stdout.Contains("Enabled", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ProbeCleanupException)
        {
            // Продолжать подбор с незавершённым PowerShell-процессом нельзя.
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Состояние TCP timestamps не определено; рецепты, которым они нужны, будут пропущены.");
            return false;
        }
    }

    public Zapret2StartRequest CreateProductionStartRequest(
        Zapret2AdaptiveRecipe recipe,
        int interfaceIndex,
        string? logPath = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var bundle = FindBundle();

        var arguments = new List<string>
        {
            "--wf-l3=ipv4",
            $"--wf-iface={interfaceIndex}",
            "--wf-tcp-out=443",
            "--wf-tcp-empty=0",
            "--lua-init=@" + Path.Combine(bundle.LuaDirectory, "zapret-lib.lua"),
            "--lua-init=@" + Path.Combine(bundle.LuaDirectory, "zapret-antidpi.lua"),
            "--filter-tcp=443",
            "--filter-l7=tls"
        };

        AddActualTlsGuardIfRequired(arguments, recipe);
        if (!string.IsNullOrWhiteSpace(recipe.Init))
            arguments.Add("--lua-init=" + recipe.Init);

        arguments.AddRange(recipe.Arguments);

        return new Zapret2StartRequest(
            bundle.ExecutablePath,
            bundle.WorkingDirectory,
            arguments,
            $"Adaptive #{recipe.Number}: {recipe.DisplayName}",
            logPath);
    }

    public async Task<AdaptiveProbeMetrics> MeasureAsync(
        Zapret2AdaptiveRecipe? recipe,
        string? fixedVideoId,
        string runDirectory,
        int interfaceIndex,
        int sourcePortCount,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(runDirectory);
        var phase = recipe is null ? "baseline" : $"recipe_{recipe.Number}_{Guid.NewGuid():N}";
        var engineLogPath = Path.Combine(runDirectory, phase + "_winws2.log");
        var preflightLogPath = recipe is null ? null : Path.Combine(runDirectory, phase + "_preflight.log");
        var diagnosticFilePath = Path.Combine(runDirectory, phase + "_probe.json");
        var metrics = new ProbeMeasurementState(diagnosticFilePath, preflightLogPath, engineLogPath);
        var failureStage = "Preparation";
        Process? engineProcess = null;
        ProbeSourcePortLease? portLease = null;
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNoCompetingEngine();

            var bundle = FindBundle();
            var activePortLease = new ProbeSourcePortLease(Math.Clamp(sourcePortCount, 8, 128));
            portLease = activePortLease;
            IReadOnlyList<string> probeArguments = recipe is null
                ? Array.Empty<string>()
                : CreateProbeArguments(recipe, bundle, interfaceIndex, activePortLease.Ports);

            var probeManifest = new
            {
                SchemaVersion = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                Phase = phase,
                Recipe = recipe,
                InterfaceIndex = interfaceIndex,
                EnginePath = bundle.ExecutablePath,
                WorkingDirectory = bundle.WorkingDirectory,
                FixedVideoId = fixedVideoId,
                RequestTimeout = timeout,
                SourcePorts = activePortLease.Ports,
                PreflightArguments = recipe is null
                    ? Array.Empty<string>()
                    : new[] { "--intercept=0" }.Concat(probeArguments).ToArray(),
                EngineArguments = probeArguments,
                PreflightLogPath = preflightLogPath,
                EngineLogPath = engineLogPath
            };
            await File.WriteAllTextAsync(
                diagnosticFilePath,
                JsonSerializer.Serialize(probeManifest, ProbeJsonOptions),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);

            if (recipe is not null)
            {
                failureStage = "LuaPreflight";
                await RunPreflightAsync(
                    bundle,
                    probeArguments,
                    preflightLogPath!,
                    cancellationToken).ConfigureAwait(false);

                EnsureNoCompetingEngine();
                failureStage = "Winws2Startup";
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    var startedProcess = StartEngine(
                        bundle,
                        probeArguments,
                        out stdoutTask,
                        out stderrTask);
                    engineProcess = startedProcess;
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);

                    if (!startedProcess.HasExited)
                        break;

                    var exitCode = startedProcess.ExitCode;
                    var startupOutput = await CollectEngineOutputAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                    await File.AppendAllTextAsync(
                        engineLogPath,
                        $"===== winws2 startup attempt {attempt}/3; exit={exitCode} ====={Environment.NewLine}{startupOutput}{Environment.NewLine}",
                        new UTF8Encoding(false),
                        CancellationToken.None).ConfigureAwait(false);

                    startedProcess.Dispose();
                    engineProcess = null;

                    // При редкой ошибке инициализации Cygwin DLL используется повторный запуск;
                    // любая другая ранняя ошибка сразу попадает в диагностику.
                    if (exitCode != unchecked((int)0xC0000142) || attempt == 3)
                    {
                        return metrics.Build() with
                        {
                            FailureStage = "Winws2Startup",
                            FailureReason = $"winws2 завершился при запуске (код {exitCode}, попытка {attempt}/3). Лог: {engineLogPath}. {LimitText(startupOutput, 1000)}"
                        };
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken)
                        .ConfigureAwait(false);
                }

                if (engineProcess is null)
                {
                    return metrics.Build() with
                    {
                        FailureStage = "Winws2Startup",
                        FailureReason = $"Не удалось запустить winws2 после трёх попыток. Лог: {engineLogPath}."
                    };
                }
            }

            using var client = CreateProbeClient(activePortLease, metrics, timeout);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            if (recipe is null)
                metrics.SetPing(await TryPingYoutubeAsync(timeoutCts.Token).ConfigureAwait(false));

            failureStage = "YouTubePage";
            var pageResult = await GetYoutubePageAsync(client, metrics, timeoutCts.Token).ConfigureAwait(false);
            var pageHtml = pageResult.Html;
            if (!pageResult.Success || pageHtml is null)
            {
                return metrics.Build() with
                {
                    FailureStage = pageResult.FailureStage ?? "YouTubePage",
                    FailureReason = pageResult.FailureReason
                        ?? "YouTube did not return HTML content for the landing page."
                };
            }

            IReadOnlyList<string> videoIds = !string.IsNullOrWhiteSpace(fixedVideoId)
                ? new[] { fixedVideoId! }
                : ExtractVideoIds(pageHtml);

            if (videoIds.Count == 0)
                videoIds = ["M7lc1UVf-VE", "aqz-KE-bpKQ"];

            string? lastVideoFailure = null;
            var lastVideoFailureStage = "YouTubePlayerApi";
            foreach (var videoId in videoIds.Take(4))
            {
                timeoutCts.Token.ThrowIfCancellationRequested();
                failureStage = "YouTubePlayerApi";
                metrics.SetVideoIdAttempt(videoId);
                var player = await GetVideoStreamUrlAsync(
                    client,
                    pageResult.ApiKey!,
                    pageResult.ClientVersion!,
                    videoId,
                    timeoutCts.Token).ConfigureAwait(false);

                if (!player.Success || player.Url is null)
                {
                    lastVideoFailureStage = "YouTubePlayerApi";
                    lastVideoFailure = player.FailureReason;
                    continue;
                }

                metrics.SetVideoMetadata(videoId, player.Height);
                failureStage = "GooglevideoSegment";
                var segment = await DownloadVideoRangeAsync(
                    client,
                    player,
                    timeoutCts.Token).ConfigureAwait(false);

                if (!segment.Success)
                {
                    lastVideoFailureStage = "GooglevideoSegment";
                    lastVideoFailure = segment.FailureReason;
                    continue;
                }

                if (segment.StatusCode is not { } segmentStatus)
                {
                    lastVideoFailureStage = "GooglevideoSegment";
                    lastVideoFailure = "Googlevideo returned a successful result without an HTTP status code.";
                    continue;
                }

                metrics.SetVideoResult(
                    videoId,
                    player.Height,
                    segmentStatus,
                    segment.Bytes,
                    segment.DurationMilliseconds,
                    segment.Protocol);

                return metrics.Build();
            }

            return metrics.Build() with
            {
                FailureStage = lastVideoFailureStage,
                FailureReason = lastVideoFailure
                    ?? "Страница YouTube открылась, но не удалось получить доступный видеосегмент."
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ProbeCleanupException)
        {
            // A helper process that could not be confirmed stopped invalidates isolation.
            // Abort the whole run instead of treating this as one failed recipe.
            throw;
        }
        catch (OperationCanceledException)
        {
            var timedOutStage = failureStage switch
            {
                "YouTubePage" => "YouTubePageTimeout",
                "YouTubePlayerApi" => "YouTubePlayerApiTimeout",
                "GooglevideoSegment" => "GooglevideoSegmentTimeout",
                _ => failureStage + "Timeout"
            };

            return metrics.Build() with
            {
                FailureStage = timedOutStage,
                FailureReason = $"Проба превысила лимит {timeout.TotalSeconds:0.#} с на этапе {failureStage}."
            };
        }
        catch (InvalidOperationException exception)
            when (exception.Message.Contains("Найден запущенный процесс", StringComparison.Ordinal))
        {
            // A competing engine appearing during the scan invalidates all subsequent
            // comparisons. Abort the run rather than recording hundreds of identical skips.
            throw new ProbeEnvironmentException(
                "Во время автономного подбора обнаружен другой DPI-процесс. Сравнение стратегий прервано: " + exception.Message,
                exception);
        }
        catch (Exception exception) when (FindNameResolutionSocketException(exception) is not null)
        {
            var dnsException = FindNameResolutionSocketException(exception)!;
            return metrics.Build() with
            {
                FailureStage = "DnsResolution",
                FailureReason = $"Системный DNS не смог разрешить имя хоста (код {dnsException.SocketErrorCode}): {LimitText(exception.Message, 900)}"
            };
        }
        catch (FileNotFoundException exception)
        {
            var missingGuard = exception.Message.Contains("Lua guard Igareck ActualTLS", StringComparison.Ordinal);
            return metrics.Build() with
            {
                FailureStage = missingGuard ? "RequiredLuaModuleMissing" : "EngineMissing",
                FailureReason = LimitText(exception.Message, 1200)
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Ошибка изолированной YouTube-пробы для рецепта {RecipeNumber}.",
                recipe?.Number);
            return metrics.Build() with
            {
                FailureStage = failureStage,
                FailureReason = LimitText(exception.Message, 1200)
            };
        }
        finally
        {
            try
            {
                if (engineProcess is not null)
                {
                    Exception? stopFailure = null;
                    try
                    {
                        await StopEngineAsync(engineProcess).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        stopFailure = exception;
                        _logger.LogError(exception,
                            "Не удалось подтвердить остановку тестового winws2 для рецепта {RecipeNumber}. Дальнейшие пробы запрещены.",
                            recipe?.Number);
                    }

                    try
                    {
                        var output = await CollectEngineOutputAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                        await File.AppendAllTextAsync(
                            engineLogPath,
                            output,
                            new UTF8Encoding(false),
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(exception,
                            "Не удалось сохранить вывод winws2 для пробы {RecipeNumber}.",
                            recipe?.Number);
                    }
                    finally
                    {
                        engineProcess.Dispose();
                    }

                    if (stopFailure is not null)
                    {
                        throw new InvalidOperationException(
                            "Не удалось гарантировать остановку тестового winws2. Подбор прерван, чтобы не смешивать стратегии.",
                            stopFailure);
                    }
                }
            }
            finally
            {
                // Source ports remain reserved until the matching WinDivert process is confirmed stopped.
                portLease?.Dispose();
            }
        }
    }

    internal static NetworkStream CreateProbeNetworkStream(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return new NetworkStream(socket, ownsSocket: false);
    }

    private ProbeHttpClient CreateProbeClient(
        ProbeSourcePortLease lease,
        ProbeMeasurementState metrics,
        TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.GZip
                | DecompressionMethods.Deflate
                | DecompressionMethods.Brotli,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = timeout,
            PooledConnectionLifetime = TimeSpan.FromSeconds(15),
            MaxConnectionsPerServer = 2
        };

        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host;
            var addressesWatch = Stopwatch.StartNew();
            var resolution = await AdaptiveDnsResolver.ResolveAsync(host, cancellationToken)
                .ConfigureAwait(false);
            metrics.AddDns(addressesWatch.Elapsed.TotalMilliseconds, resolution.Method);
            if (resolution.UsedTcpFallback)
            {
                _logger.LogWarning(
                    "System DNS failed for {Host} with {SystemDnsError}; DNS-over-TCP fallback resolved it via {DnsServer}.",
                    host,
                    resolution.SystemDnsError,
                    resolution.DnsServer);
            }

            var addresses = resolution.Addresses;

            Exception? lastError = null;
            foreach (var address in addresses.Where(address => address.AddressFamily == AddressFamily.InterNetwork))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var socket = lease.Rent();
                try
                {
                    var connectWatch = Stopwatch.StartNew();
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken)
                        .ConfigureAwait(false);
                    metrics.AddTcp(connectWatch.Elapsed.TotalMilliseconds);
                    // The lease owns the socket. Disposing this stream must not release
                    // the source port while the test winws2 raw filter is still active.
                    return CreateProbeNetworkStream(socket);
                }
                catch (Exception exception) when (
                    exception is SocketException or IOException or OperationCanceledException)
                {
                    // Keep even failed connection sockets bound until the paired winws2 exits.
                    // Otherwise another process could reuse a source port still present in its filter.
                    lastError = exception;
                    if (exception is OperationCanceledException)
                        throw;
                }
            }

            throw new IOException(
                $"Не удалось установить IPv4-соединение с {host}:{context.DnsEndPoint.Port} через выделенный source port.",
                lastError);
        };

        return new ProbeHttpClient(new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        });
    }

    private static List<string> CreateProbeArguments(
        Zapret2AdaptiveRecipe recipe,
        EngineBundle bundle,
        int interfaceIndex,
        IReadOnlyList<int> ports)
    {
        var outboundPorts = string.Join(" or ", ports.Select(port => $"tcp.SrcPort == {port}"));
        var inboundPorts = string.Join(" or ", ports.Select(port => $"tcp.DstPort == {port}"));
        var rawFilter = $"tcp and ((outbound and ({outboundPorts})) or (inbound and ({inboundPorts})))";

        var arguments = new List<string>
        {
            "--wf-l3=ipv4",
            $"--wf-iface={interfaceIndex}",
            "--wf-tcp-out=443",
            "--wf-tcp-empty=0",
            $"--wf-raw-filter={rawFilter}",
            "--lua-init=@" + Path.Combine(bundle.LuaDirectory, "zapret-lib.lua"),
            "--lua-init=@" + Path.Combine(bundle.LuaDirectory, "zapret-antidpi.lua"),
            "--filter-tcp=443",
            "--filter-l7=tls"
        };

        AddActualTlsGuardIfRequired(arguments, recipe);
        if (!string.IsNullOrWhiteSpace(recipe.Init))
            arguments.Add("--lua-init=" + recipe.Init);

        arguments.AddRange(recipe.Arguments);

        var assertions = BuildLuaPreflightAssertions(recipe);
        if (assertions.Count > 0)
            arguments.Add("--lua-init=" + string.Join("; ", assertions));

        return arguments;
    }

    internal static IReadOnlyList<string> BuildLuaPreflightAssertions(Zapret2AdaptiveRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);

        var assertions = recipe.Arguments
            .Where(argument => argument.StartsWith("--lua-desync=", StringComparison.Ordinal))
            .Select(argument => argument["--lua-desync=".Length..].Split(':')[0])
            .Where(handler => Regex.IsMatch(handler, @"\A[a-zA-Z0-9_]+\z", RegexOptions.CultureInvariant))
            .Distinct(StringComparer.Ordinal)
            .Select(handler => $"assert(type(_G['{handler}'])=='function','missing Lua handler {handler}')")
            .ToList();

        // Zapret2 lua_init() runs lua_init_blobs() before lua_init_scripts(); the C engine
        // exports built-in blobs (including fake_default_tls) into Lua globals with lua_setglobal.
        if (recipe.StockTlsPattern)
        {
            assertions.Add(
                "assert(type(_G['fake_default_tls'])=='string','missing built-in TLS blob fake_default_tls')");
        }

        return assertions;
    }

    private static void AddActualTlsGuardIfRequired(
        List<string> arguments,
        Zapret2AdaptiveRecipe recipe)
    {
        if (!recipe.RequiresActualTlsGuard)
            return;

        var guardPath = Path.Combine(
            AppContext.BaseDirectory,
            "Resources",
            "Zapret2",
            "Igareck_ActualTLS_20261023_public_v1.lua");

        if (!File.Exists(guardPath))
        {
            throw new FileNotFoundException(
                "Для выбранного рецепта нужен Lua guard Igareck ActualTLS; файл отсутствует в поставке.",
                guardPath);
        }

        const string expectedGuardSha256 =
            "314f436bdd9a0e93a857452019f0d2ddd8a40a43deec42a9357f6a9f35c96e9e";
        var actualGuardSha256 = SHA256.HashData(File.ReadAllBytes(guardPath));
        if (!CryptographicOperations.FixedTimeEquals(
            actualGuardSha256,
            Convert.FromHexString(expectedGuardSha256)))
        {
            throw new InvalidDataException(
                "SHA-256 Lua guard Igareck ActualTLS не совпадает с закреплённой версией. Рецепт отклонён.");
        }

        arguments.Add("--lua-init=@" + guardPath);
    }

    private async Task RunPreflightAsync(
        EngineBundle bundle,
        IReadOnlyList<string> probeArguments,
        string logPath,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string> { "--intercept=0" };
        arguments.AddRange(probeArguments);

        using var process = StartProcess(bundle, arguments, redirectOutput: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));

        // Читаем вывод без cancellation token: после остановки процесса он должен попасть в журнал,
        // даже если пользователь отменил текущий эксперимент.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ProbeCleanupException? cleanupFailure = null;
            try
            {
                await StopAuxiliaryProcessAsync(process, "Lua preflight --intercept=0").ConfigureAwait(false);
            }
            catch (ProbeCleanupException exception)
            {
                cleanupFailure = exception;
            }

            await DrainProcessOutputAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            var cancelledOutput = await CollectEngineOutputAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            try
            {
                await File.WriteAllTextAsync(logPath, cancelledOutput, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "Не удалось записать лог Lua preflight после отмены.");
            }

            if (cleanupFailure is not null)
                throw cleanupFailure;

            if (cancellationToken.IsCancellationRequested)
                throw;

            throw new TimeoutException("Lua preflight через --intercept=0 не завершился за 12 секунд.");
        }

        var output = await CollectProcessOutputAsync(stdoutTask, stderrTask).ConfigureAwait(false);
        await File.WriteAllTextAsync(logPath, output, cancellationToken).ConfigureAwait(false);

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"Рецепт не прошёл Lua preflight (exit code {process.ExitCode}). Лог: {logPath}. {LimitText(output, 1200)}");
    }

    private static Process StartEngine(
        EngineBundle bundle,
        IReadOnlyList<string> arguments,
        out Task<string> stdoutTask,
        out Task<string> stderrTask)
    {
        var process = StartProcess(bundle, arguments, redirectOutput: true);
        stdoutTask = process.StandardOutput.ReadToEndAsync();
        stderrTask = process.StandardError.ReadToEndAsync();
        return process;
    }

    private static Process StartProcess(
        EngineBundle bundle,
        IReadOnlyList<string> arguments,
        bool redirectOutput)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = bundle.ExecutablePath,
            WorkingDirectory = bundle.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = redirectOutput
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Не удалось запустить winws2.exe.");
        }

        return process;
    }

    private async Task StopEngineAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }
        catch (ArgumentException)
        {
            // Процесс уже завершился.
        }
        catch (InvalidOperationException)
        {
            // Процесс завершился между проверкой и остановкой.
        }
        catch (TimeoutException)
        {
            TryKill(process);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            _logger.LogWarning(exception, "Windows не смогла штатно остановить тестовый winws2; выполняется повторная остановка.");
            TryKill(process);
        }

        // Не разрешаем запускать следующую стратегию, пока предыдущий winws2 жив.
        try
        {
            if (!process.HasExited)
            {
                TryKill(process);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (
            exception is TimeoutException or InvalidOperationException
                or ArgumentException or System.ComponentModel.Win32Exception)
        {
            if (!process.HasExited)
                throw new InvalidOperationException(
                    "Тестовый winws2 не удалось остановить. Подбор прерван, чтобы не смешивать DPI-стратегии.",
                    exception);
        }

        if (!process.HasExited)
            throw new InvalidOperationException(
                "Тестовый winws2 всё ещё работает после запроса остановки. Следующая проба запрещена.");
    }

    private static async Task<string> CollectProcessOutputAsync(
        Task<string> stdoutTask,
        Task<string> stderrTask)
    {
        var stdout = await stdoutTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        var stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        return stdout + Environment.NewLine + stderr;
    }

    private static async Task<string> CollectEngineOutputAsync(
        Task<string>? stdoutTask,
        Task<string>? stderrTask)
    {
        var parts = new List<string>(2);
        foreach (var task in new[] { stdoutTask, stderrTask })
        {
            if (task is null)
                continue;

            try
            {
                var output = await task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(output))
                    parts.Add(output);
            }
            catch (Exception exception) when (exception is TimeoutException or IOException or ObjectDisposedException)
            {
                parts.Add("[Не удалось полностью прочитать вывод winws2: " + exception.Message + "]");
            }
        }

        return string.Join(Environment.NewLine, parts);
    }

    private static async Task<YoutubePageResult> GetYoutubePageAsync(
        ProbeHttpClient probe,
        ProbeMeasurementState metrics,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/");
        AddBrowserHeaders(request);

        var stopwatch = Stopwatch.StartNew();
        using var response = await probe.Client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        var ttfb = stopwatch.Elapsed.TotalMilliseconds;
        var body = await ReadAtMostAsync(response.Content, MaximumPageBytes, cancellationToken)
            .ConfigureAwait(false);
        var html = Encoding.UTF8.GetString(body);

        var inspection = YoutubeLandingPageClassifier.Inspect(
            html,
            response.StatusCode,
            response.RequestMessage?.RequestUri);

        metrics.SetPageResult(
            inspection.IsAccepted,
            (int)response.StatusCode,
            ttfb,
            body.LongLength,
            response.Version.ToString());

        if (!inspection.IsAccepted)
            return YoutubePageResult.Fail(inspection.FailureReason!, inspection.FailureStage);

        var apiKey = ExtractString(html, "INNERTUBE_API_KEY");
        var clientVersion = ExtractString(html, "INNERTUBE_CLIENT_VERSION");

        if (string.IsNullOrWhiteSpace(apiKey))
            return YoutubePageResult.Fail("В ответе YouTube не найден INNERTUBE_API_KEY.");
        if (string.IsNullOrWhiteSpace(clientVersion))
            return YoutubePageResult.Fail("В ответе YouTube не найден INNERTUBE_CLIENT_VERSION.");

        return YoutubePageResult.Ok(html, apiKey, clientVersion);
    }

    private static async Task<PlayerStreamResult> GetVideoStreamUrlAsync(
        ProbeHttpClient probe,
        string apiKey,
        string clientVersion,
        string videoId,
        CancellationToken cancellationToken)
    {
        var endpoint = "https://www.youtube.com/youtubei/v1/player?key="
            + Uri.EscapeDataString(apiKey)
            + "&prettyPrint=false";

        var payload = JsonSerializer.Serialize(new
        {
            context = new
            {
                client = new
                {
                    clientName = "WEB",
                    clientVersion,
                    hl = "en",
                    gl = "US"
                }
            },
            videoId
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        AddBrowserHeaders(request);
        request.Headers.Referrer = new Uri("https://www.youtube.com/");

        using var response = await probe.Client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return PlayerStreamResult.Fail($"YouTube player API вернул HTTP {(int)response.StatusCode}.");

        var body = await ReadAtMostAsync(response.Content, MaximumPlayerResponseBytes, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (!root.TryGetProperty("playabilityStatus", out var playability)
                || playability.ValueKind != JsonValueKind.Object
                || !playability.TryGetProperty("status", out var status)
                || !string.Equals(status.GetString(), "OK", StringComparison.Ordinal))
            {
                var reason = playability.ValueKind == JsonValueKind.Object
                    && playability.TryGetProperty("reason", out var reasonElement)
                    ? reasonElement.GetString()
                    : "Видеоплеер не вернул playabilityStatus=OK.";
                return PlayerStreamResult.Fail(reason ?? "Видео недоступно.");
            }

            if (!root.TryGetProperty("streamingData", out var streamingData)
                || streamingData.ValueKind != JsonValueKind.Object)
            {
                return PlayerStreamResult.Fail("YouTube не вернул streamingData.");
            }

            var formatRows = new List<JsonElement>();
            if (streamingData.TryGetProperty("adaptiveFormats", out var adaptiveFormats)
                && adaptiveFormats.ValueKind == JsonValueKind.Array)
                formatRows.AddRange(adaptiveFormats.EnumerateArray());
            if (streamingData.TryGetProperty("formats", out var muxedFormats)
                && muxedFormats.ValueKind == JsonValueKind.Array)
                formatRows.AddRange(muxedFormats.EnumerateArray());

            var candidates = formatRows
                .Where(format =>
                    format.TryGetProperty("mimeType", out var mimeType)
                    && (mimeType.GetString()?.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase) == true
                        || mimeType.GetString()?.StartsWith("video/webm", StringComparison.OrdinalIgnoreCase) == true)
                    && format.TryGetProperty("url", out var url)
                    && !string.IsNullOrWhiteSpace(url.GetString()))
                .Select(format => new
                {
                    Url = format.GetProperty("url").GetString()!,
                    Height = format.TryGetProperty("height", out var height) && height.TryGetInt32(out var value)
                        ? value
                        : 0
                })
                .OrderBy(item => item.Height > 1080 ? 1 : 0)
                .ThenByDescending(item => item.Height)
                .ToArray();

            var selected = candidates.FirstOrDefault();
            return selected is null
                ? PlayerStreamResult.Fail("Не найден прямой URL видеопотока без decipher signatureCipher.")
                : PlayerStreamResult.Ok(selected.Url, selected.Height);
        }
        catch (JsonException exception)
        {
            return PlayerStreamResult.Fail("Не удалось разобрать ответ YouTube player API: " + exception.Message);
        }
    }

    private static async Task<double?> TryPingYoutubeAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync("www.youtube.com", 1500)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (Exception exception) when (
            exception is PingException or SocketException or OperationCanceledException)
        {
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw;
            return null;
        }
    }

    private static async Task<VideoSegmentResult> DownloadVideoRangeAsync(
        ProbeHttpClient probe,
        PlayerStreamResult player,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, player.Url);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, VideoRangeBytes - 1);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("*/*");
        request.Headers.Referrer = new Uri("https://www.youtube.com/");

        var stopwatch = Stopwatch.StartNew();
        using var response = await probe.Client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode is not (HttpStatusCode.PartialContent or HttpStatusCode.OK))
            return VideoSegmentResult.Fail((int)response.StatusCode,
                $"Googlevideo вернул HTTP {(int)response.StatusCode} при запросе диапазона байтов.");

        var bytes = await ReadAtMostAsync(response.Content, VideoRangeBytes, cancellationToken)
            .ConfigureAwait(false);
        var duration = stopwatch.Elapsed.TotalMilliseconds;

        if (bytes.Length < 32 * 1024)
            return VideoSegmentResult.Fail((int)response.StatusCode,
                $"Получено слишком мало данных видеопотока: {bytes.Length} байт.");

        return VideoSegmentResult.Ok(
            (int)response.StatusCode,
            bytes.LongLength,
            duration,
            response.Version.ToString());
    }

    private static async Task<byte[]> ReadAtMostAsync(
        HttpContent content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var buffer = new byte[32 * 1024];

        while (output.Length < maximumBytes)
        {
            var requestBytes = (int)Math.Min(buffer.Length, maximumBytes - output.Length);
            var count = await input.ReadAsync(buffer.AsMemory(0, requestBytes), cancellationToken)
                .ConfigureAwait(false);
            if (count == 0)
                break;

            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }

        return output.ToArray();
    }

    private static IReadOnlyList<string> ExtractVideoIds(string html)
    {
        var ids = VideoIdRegex().Matches(html)
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .Take(12)
            .ToArray();

        return ids;
    }

    private static string? ExtractString(string html, string key)
    {
        var escapedKey = Regex.Escape(key);
        var pattern = $"[\"']{escapedKey}[\"']\\s*:\\s*[\"']([^\"']+)[\"']";
        return Regex.Match(html, pattern, RegexOptions.CultureInvariant)
            is { Success: true } match
            ? match.Groups[1].Value
            : null;
    }

    private static void AddBrowserHeaders(HttpRequestMessage request)
    {
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8");
        request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
    }

    private void EnsureNoCompetingEngine()
    {
        // winws2 проверяется через общий менеджер FluxRoute: он знает PID и отличает
        // управляемый приложением runtime от процесса из другого каталога.
        var winws2Snapshot = _zapret2ProcessHost.Snapshot();
        var winws2Conflict = BuildWinws2ConflictMessage(winws2Snapshot, ProcessPathResolver.Resolve);
        if (!string.IsNullOrWhiteSpace(winws2Conflict))
            throw new InvalidOperationException(winws2Conflict);

        // Legacy Zapret1 и сторонние DPI-процессы по-прежнему блокируют изолированную пробу.
        // Не завершаем их автоматически: только сообщаем точный PID и путь.
        foreach (var name in new[] { "winws", "nfqws2", "nfqws", "goodbyedpi" })
        {
            var processes = Process.GetProcessesByName(name);
            var conflicts = new List<string>();
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.HasExited)
                            continue;

                        var executablePath = ProcessPathResolver.Resolve(process.Id);
                        conflicts.Add(
                            $"PID {process.Id}; EXE={(string.IsNullOrWhiteSpace(executablePath) ? "путь недоступен" : executablePath)}");
                    }
                    catch (Exception exception) when (
                        exception is ArgumentException or InvalidOperationException
                            or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // Процесс мог завершиться во время снимка; не приписываем его другому владельцу.
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }

            if (conflicts.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Найден конкурирующий DPI-процесс {name}: {string.Join("; ", conflicts)}. " +
                    "Изолированный подбор невозможен, пока он работает. FluxRoute не завершал этот процесс.");
            }
        }
    }

    internal static string? BuildWinws2ConflictMessage(
        Zapret2ProcessSnapshot snapshot,
        Func<int, string?> processPathResolver)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(processPathResolver);

        if (!snapshot.IsKnown)
        {
            return "Не удалось безопасно проверить состояние winws2 через общий менеджер FluxRoute. " +
                   (string.IsNullOrWhiteSpace(snapshot.Detail) ? "Состояние процесса неизвестно." : snapshot.Detail);
        }

        if (!snapshot.IsRunning && snapshot.ProcessIds.Count == 0)
            return null;

        if (snapshot.ProcessIds.Count == 0)
        {
            return "Менеджер FluxRoute сообщил, что winws2 работает, но не вернул PID. " +
                   "Подбор заблокирован, чтобы не смешивать стратегии.";
        }

        var descriptions = new List<string>(snapshot.ProcessIds.Count);
        foreach (var processId in snapshot.ProcessIds.Distinct().Order())
        {
            string? executablePath;
            try
            {
                executablePath = processPathResolver(processId);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                executablePath = null;
            }

            var isProfileConfirmed = snapshot.ProfileConfirmedProcessIds.Contains(processId);
            var isFluxRouteOwned = snapshot.OwnedProcessIds.Contains(processId);
            var ownership = isProfileConfirmed
                ? "запущен текущим FluxRoute с подтверждённым профилем"
                : isFluxRouteOwned
                    ? "запущен из runtime FluxRoute, но профиль не подтверждён (возможно, остался после предыдущего запуска)"
                    : string.IsNullOrWhiteSpace(executablePath)
                        ? "владелец не установлен: путь к EXE недоступен"
                        : "внешний процесс или runtime из другого каталога";

            descriptions.Add(
                $"PID {processId}: {ownership}; EXE={(string.IsNullOrWhiteSpace(executablePath) ? "путь недоступен" : executablePath)}");
        }

        return "Обнаружен работающий процесс winws2; изолированный подбор остановлен. " +
               string.Join(" | ", descriptions) +
               ". Остановите действующую защиту или другой DPI-инструмент и повторите запуск. " +
               "FluxRoute не завершал обнаруженный процесс.";
    }

    private EngineBundle FindBundle(bool forceRefresh = false)
    {
        lock (_bundleGate)
        {
            var cached = _cachedBundle;
            if (!forceRefresh
                && cached is not null
                && Directory.Exists(cached.RootDirectory)
                && File.Exists(cached.ExecutablePath))
            {
                return cached;
            }

            var root = Zapret2EngineLocator.FindEngineDirectory();
            if (root is null)
            {
                _cachedBundle = null;
                throw new FileNotFoundException(
                    "Не найден совместимый Windows-комплект Zapret2. Установите официальный комплект кнопкой «Установить Zapret2» в YouTube Adaptive Lab. Legacy-папка engine/ (Zapret1) намеренно не используется.");
            }

            var executable = Zapret2EngineLocator.FindExecutablePath(root)
                ?? throw new FileNotFoundException($"В каталоге Zapret2 не найден winws2.exe: {root}");
            var luaDirectory = Path.Combine(root, "lua");

            _cachedBundle = new EngineBundle(
                root,
                executable,
                Path.GetDirectoryName(executable)!,
                luaDirectory);

            return _cachedBundle;
        }
    }

    private static SocketException? FindNameResolutionSocketException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SocketException socketException
                && socketException.SocketErrorCode is SocketError.HostNotFound
                    or SocketError.NoData
                    or SocketError.TryAgain)
            {
                return socketException;
            }
        }

        return null;
    }

    private static string LimitText(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var normalized = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= maximumLength
            ? normalized
            : normalized[..maximumLength] + "…";
    }

    private static async Task StopAuxiliaryProcessAsync(Process process, string operation)
    {
        if (!process.HasExited)
            TryKill(process);

        try
        {
            await process.WaitForExitAsync()
                .WaitAsync(TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is TimeoutException
                or InvalidOperationException
                or ArgumentException
                or System.ComponentModel.Win32Exception)
        {
            if (!process.HasExited)
            {
                throw new ProbeCleanupException(
                    $"Не удалось завершить процесс {process.ProcessName} (PID {process.Id}) после этапа «{operation}». Изоляция не подтверждена; подбор прерван.",
                    exception);
            }
        }
    }

    private static async Task DrainProcessOutputAsync(params Task<string>[] outputTasks)
    {
        try
        {
            await Task.WhenAll(outputTasks)
                .WaitAsync(TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is TimeoutException
                or IOException
                or ObjectDisposedException)
        {
            // Основная причина (отмена/тайм-аут) уже записана вызывающим кодом.
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            // Процесс завершился между проверкой и остановкой либо Windows отказала в остановке.
        }
    }

    private sealed class ProbeEnvironmentException : InvalidOperationException
    {
        public ProbeEnvironmentException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed class ProbeCleanupException : InvalidOperationException
    {
        public ProbeCleanupException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed record EngineBundle(
        string RootDirectory,
        string ExecutablePath,
        string WorkingDirectory,
        string LuaDirectory);

    private sealed class ProbeHttpClient : IDisposable
    {
        public ProbeHttpClient(HttpClient client) => Client = client;
        public HttpClient Client { get; }
        public void Dispose() => Client.Dispose();
    }

    private sealed class ProbeMeasurementState
    {
        private readonly object _sync = new();
        private readonly string _diagnosticFilePath;
        private readonly string? _preflightLogPath;
        private readonly string _engineLogPath;
        private double? _pingMilliseconds;
        private bool _videoMetadataSucceeded;

        public ProbeMeasurementState(
            string diagnosticFilePath,
            string? preflightLogPath,
            string engineLogPath)
        {
            _diagnosticFilePath = diagnosticFilePath;
            _preflightLogPath = preflightLogPath;
            _engineLogPath = engineLogPath;
        }
        private readonly List<double> _dns = [];
        private readonly HashSet<string> _dnsResolutionMethods = new(StringComparer.Ordinal);
        private readonly List<double> _tcp = [];
        private bool _pageSucceeded;
        private int? _pageStatus;
        private double? _pageTtfb;
        private long _pageBytes;
        private string? _protocol;
        private string? _videoId;
        private int? _height;
        private int? _segmentStatus;
        private long _segmentBytes;
        private double? _segmentDuration;

        public void AddDns(double milliseconds, string resolutionMethod)
        {
            lock (_sync)
            {
                _dns.Add(milliseconds);
                if (!string.IsNullOrWhiteSpace(resolutionMethod))
                    _dnsResolutionMethods.Add(resolutionMethod);
            }
        }

        public void AddTcp(double milliseconds)
        {
            lock (_sync) _tcp.Add(milliseconds);
        }

        public void SetPing(double? milliseconds)
        {
            lock (_sync) _pingMilliseconds = milliseconds;
        }

        public void SetVideoIdAttempt(string videoId)
        {
            lock (_sync)
            {
                // Сохраняем последний проверяемый ID. При успешном ответе Player API
                // он будет заменён ID видео, сегмент которого действительно измерялся.
                _videoId = videoId;
            }
        }

        public void SetVideoMetadata(string videoId, int height)
        {
            lock (_sync)
            {
                _videoId = videoId;
                _height = height;
                _videoMetadataSucceeded = true;
            }
        }

        public void SetPageResult(bool success, int status, double ttfb, long bytes, string protocol)
        {
            lock (_sync)
            {
                _pageSucceeded = success;
                _pageStatus = status;
                _pageTtfb = ttfb;
                _pageBytes = bytes;
                _protocol = protocol;
            }
        }

        public void SetVideoResult(string videoId, int height, int status, long bytes, double duration, string protocol)
        {
            lock (_sync)
            {
                _videoId = videoId;
                _height = height;
                _videoMetadataSucceeded = true;
                _segmentStatus = status;
                _segmentBytes = bytes;
                _segmentDuration = duration;
                _protocol = protocol;
            }
        }

        public AdaptiveProbeMetrics Build()
        {
            lock (_sync)
            {
                var tcp = _tcp.Count > 0 ? _tcp.Average() : (double?)null;
                var dns = _dns.Count > 0 ? _dns.Average() : (double?)null;
                var segmentRate = _segmentDuration is > 0
                    ? _segmentBytes / (_segmentDuration.Value / 1000d)
                    : (double?)null;

                return new AdaptiveProbeMetrics
                {
                    VideoId = _videoId,
                    YoutubePageSucceeded = _pageSucceeded,
                    YoutubeHttpStatus = _pageStatus,
                    YoutubeResponseHeadersMilliseconds = _pageTtfb,
                    YoutubePageBytes = _pageBytes,
                    VideoMetadataSucceeded = _videoMetadataSucceeded,
                    VideoSegmentSucceeded = _segmentBytes > 0,
                    VideoSegmentHttpStatus = _segmentStatus,
                    VideoSegmentBytes = _segmentBytes,
                    VideoSegmentDurationMilliseconds = _segmentDuration,
                    VideoSegmentBytesPerSecond = segmentRate,
                    SelectedVideoHeight = _height,
                    DnsMilliseconds = dns,
                    DnsResolutionMethod = _dnsResolutionMethods.Count > 0
                        ? string.Join("; ", _dnsResolutionMethods)
                        : null,
                    TcpConnectMilliseconds = tcp,
                    PingMilliseconds = _pingMilliseconds,
                    TransportProtocol = _protocol,
                    DiagnosticFilePath = _diagnosticFilePath,
                    PreflightLogPath = _preflightLogPath,
                    EngineLogPath = _engineLogPath
                };
            }
        }
    }

    internal sealed class ProbeSourcePortLease : IDisposable
    {
        private readonly object _sync = new();
        private readonly Queue<Socket> _available = new();
        private readonly List<Socket> _owned = [];
        private bool _disposed;

        internal ProbeSourcePortLease(int count)
        {
            if (count is < 8 or > 128)
                throw new ArgumentOutOfRangeException(nameof(count));

            try
            {
                for (var index = 0; index < count; index++)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                    {
                        ExclusiveAddressUse = true
                    };

                    try
                    {
                        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                        _owned.Add(socket);
                        _available.Enqueue(socket);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal IReadOnlyList<int> Ports
        {
            get
            {
                lock (_sync)
                    return _owned
                        .Where(socket => socket.LocalEndPoint is IPEndPoint)
                        .Select(socket => ((IPEndPoint)socket.LocalEndPoint!).Port)
                        .ToArray();
            }
        }

        internal Socket Rent()
        {
            lock (_sync)
            {
                if (_disposed || _available.Count == 0)
                    throw new IOException("Закончились выделенные исходящие порты; проба без изоляции запрещена.");

                return _available.Dequeue();
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;

                _disposed = true;
                foreach (var socket in _owned)
                {
                    try { socket.Dispose(); }
                    catch (ObjectDisposedException) { }
                }

                _available.Clear();
                _owned.Clear();
            }
        }
    }

    private sealed record YoutubePageResult(
        bool Success,
        string? Html,
        string? ApiKey,
        string? ClientVersion,
        string? FailureStage,
        string? FailureReason)
    {
        public static YoutubePageResult Ok(string html, string apiKey, string clientVersion) =>
            new(true, html, apiKey, clientVersion, null, null);

        public static YoutubePageResult Fail(string reason, string failureStage = "YouTubePage") =>
            new(false, null, null, null, failureStage, reason);
    }

    private sealed record PlayerStreamResult(bool Success, string? Url, int Height, string? FailureReason)
    {
        public static PlayerStreamResult Ok(string url, int height) => new(true, url, height, null);
        public static PlayerStreamResult Fail(string reason) => new(false, null, 0, reason);
    }

    private sealed record VideoSegmentResult(
        bool Success,
        int? StatusCode,
        long Bytes,
        double DurationMilliseconds,
        string Protocol,
        string? FailureReason)
    {
        public static VideoSegmentResult Ok(int status, long bytes, double duration, string protocol) =>
            new(true, status, bytes, duration, protocol, null);

        public static VideoSegmentResult Fail(int status, string reason) =>
            new(false, status, 0, 0, "unknown", reason);
    }

    [GeneratedRegex("\"videoId\"\\s*:\\s*\"([A-Za-z0-9_-]{11})\"", RegexOptions.CultureInvariant)]
    private static partial Regex VideoIdRegex();
}
