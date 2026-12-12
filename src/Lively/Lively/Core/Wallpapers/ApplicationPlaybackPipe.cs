using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Lively.Core.Wallpapers;

internal sealed class ApplicationPlaybackPipe : IDisposable
{
    public const string EnvironmentVariable = "LIVELY_WALLPAPER_PLAYBACK_PIPE";

    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    private readonly object stateLock = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task relay;
    private ChannelWriter<byte> client;
    private byte? latestState;
    private int disposed;

    public ApplicationPlaybackPipe()
    {
        Name = "lively-wallpaper-playback-" + Guid.NewGuid().ToString("N");
        relay = AcceptClientsAsync(CreateServer(), lifetime.Token);
    }

    public string Name { get; }

    public void SetPaused(bool paused)
    {
        byte state = paused ? (byte)1 : (byte)0;
        lock (stateLock)
        {
            if (latestState == state)
                return;

            latestState = state;
            client?.TryWrite(state);
        }
    }

    private NamedPipeServerStream CreateServer() =>
        new(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task AcceptClientsAsync(NamedPipeServerStream server, CancellationToken token)
    {
        try
        {
            while (true)
            {
                using (server)
                {
                    try
                    {
                        await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                        await RelayStatesAsync(server, token).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                    }
                }

                token.ThrowIfCancellationRequested();
                server = CreateServer();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Logger.Warn(error, "Application wallpaper playback notifications stopped.");
        }
    }

    private async Task RelayStatesAsync(NamedPipeServerStream server, CancellationToken token)
    {
        var updates = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

        lock (stateLock)
        {
            client = updates.Writer;
            if (latestState is byte current)
                client.TryWrite(current);
        }

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            // Read to detect when the client disconnects.
            var disconnected = server.ReadAsync(new byte[1].AsMemory(), connection.Token).AsTask();
            var sending = SendStatesAsync(server, updates.Reader, connection.Token);
            await Task.WhenAny(disconnected, sending).ConfigureAwait(false);
            await connection.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(disconnected, sending).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested)
        {
        }
        finally
        {
            lock (stateLock)
                client = null;
        }
    }

    private static async Task SendStatesAsync(NamedPipeServerStream server, ChannelReader<byte> updates, CancellationToken token)
    {
        var buffer = new byte[1];
        await foreach (byte state in updates.ReadAllAsync(token).ConfigureAwait(false))
        {
            buffer[0] = state;
            await server.WriteAsync(buffer.AsMemory(), token).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
            _ = StopAsync();
    }

    private async Task StopAsync()
    {
        try
        {
            await Task.WhenAll(lifetime.CancelAsync(), relay).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Logger.Warn(error, "Could not stop application wallpaper playback notifications cleanly.");
        }
        finally
        {
            lifetime.Dispose();
        }
    }
}
