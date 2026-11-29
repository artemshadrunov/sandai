using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

internal sealed class OllamaClient : IDisposable
{
    public const string Model = "qwen3.5:4b-q4_K_M";
    private const string Host = "127.0.0.1:11434";

    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri($"http://{Host}"),
        Timeout = TimeSpan.FromSeconds(120)
    };
    private Process? _server;
    private WindowsProcessJob? _job;

    public async Task<int?> EnsureServerAsync(CancellationToken cancellationToken)
    {
        if (await IsReadyAsync(cancellationToken))
            return _server is { HasExited: false } ? _server.Id : null;

        cancellationToken.ThrowIfCancellationRequested();
        if (_server is not { HasExited: false })
        {
            StopOwnedServer();
            StartServer();
        }

        var startup = Stopwatch.StartNew();
        while (startup.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (_server!.HasExited)
            {
                int exitCode = _server.ExitCode;
                StopOwnedServer();
                if (await IsReadyAsync(cancellationToken))
                    return null;
                throw new InvalidOperationException($"Ollama завершилась при запуске (код {exitCode}).");
            }

            if (await IsReadyAsync(cancellationToken))
                return _server is { HasExited: false } ? _server.Id : null;

            await Task.Delay(250, cancellationToken);
        }

        StopOwnedServer();
        throw new TimeoutException("Ollama не открыла локальный API за 15 секунд.");
    }

    public async Task<string> GenerateStructuredAsync(
        string systemPrompt, string prompt, object schema, CancellationToken cancellationToken)
    {
        using JsonDocument reply = await GenerateAsync(new
        {
            model = Model,
            system = systemPrompt,
            prompt,
            format = schema,
            stream = false,
            think = false,
            options = new { temperature = 0, num_ctx = 32768 }
        }, cancellationToken);

        string? answer = ReadString(reply.RootElement, "response");
        if (string.IsNullOrWhiteSpace(answer))
            throw new InvalidOperationException("Qwen вернула пустой ответ.");
        return answer;
    }

    private async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probe.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            using var response = await _http.GetAsync("/api/version", probe.Token);
            if (!response.IsSuccessStatusCode)
                return false;
            using var version = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(probe.Token), cancellationToken: probe.Token);
            return !string.IsNullOrEmpty(ReadString(version.RootElement, "version"));
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<JsonDocument> GenerateAsync<T>(T body, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync("/api/generate", body, cancellationToken);
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (response.IsSuccessStatusCode)
            return json;

        string? detail = ReadString(json.RootElement, "error");
        json.Dispose();
        throw new InvalidOperationException($"Ollama вернула HTTP {(int)response.StatusCode}. {detail}");
    }

    private void StartServer()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Автозапуск Ollama в прототипе доступен на Windows.");

        string installedPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Ollama", "ollama.exe");
        var info = new ProcessStartInfo(File.Exists(installedPath) ? installedPath : "ollama.exe", "serve")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.Environment["OLLAMA_HOST"] = Host;

        var job = new WindowsProcessJob();
        Process? process = null;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить Ollama.");
            job.Add(process);
            _server = process;
            _job = job;
        }
        catch
        {
            job.Dispose();
            if (process != null)
            {
                using (process)
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
            }
            throw;
        }
    }

    private void StopOwnedServer()
    {
        _job?.Dispose();
        _server?.Dispose();
        _job = null;
        _server = null;
    }

    public void Dispose()
    {
        StopOwnedServer();
        _http.Dispose();
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
