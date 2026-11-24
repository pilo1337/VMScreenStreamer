namespace VmScreenStreamer.Streaming;
public interface IRtspServer : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}
