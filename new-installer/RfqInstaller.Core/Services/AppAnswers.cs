using System.Net.Security;

namespace RfqInstaller.Core.Services;

/// <summary>
/// Whether the app answers on its port. Its service counts as running as soon as its program is launched, and
/// stayed so when the app could not start: a repair then reported success with nothing there (2026-12-31).
/// </summary>
internal sealed class AppAnswers
{
    /// <summary>A start takes under a minute; the first one after an update also changes the database.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private readonly Func<Uri, CancellationToken, Task<bool>> _answers;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ServiceControl _services;

    public AppAnswers() : this(AskAsync, Task.Delay, new ServiceControl())
    {
    }

    internal AppAnswers(
        Func<Uri, CancellationToken, Task<bool>> answers, Func<TimeSpan, CancellationToken, Task> delay, ServiceControl services)
    {
        _answers = answers;
        _delay = delay;
        _services = services;
    }

    public async Task WaitAsync(int port, string serviceName, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var limit = timeout ?? DefaultTimeout;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var address = new Uri($"https://127.0.0.1:{port}/health");
        while (!await _answers(address, cancellationToken).ConfigureAwait(false))
        {
            if (clock.Elapsed >= limit)
            {
                throw new ServiceStartException(
                    $"The files were replaced and the {serviceName} service was started, but RFQ Application did not answer " +
                    $"within {limit.TotalMinutes:0.#} minutes. Its last messages are in the installer log.",
                    await _services.FailureReportAsync(serviceName, null, cancellationToken).ConfigureAwait(false));
            }

            await _delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> AskAsync(Uri address, CancellationToken cancellationToken)
    {
        // This computer's own certificate, which Windows need not trust.
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            using var response = await client.GetAsync(address, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }
}
