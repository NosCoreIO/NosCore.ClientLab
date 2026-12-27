namespace NosCore.ClientLab.Launcher.Services;

internal static class DownloadStream
{
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(1);

    /// <summary>Reads the next bytes of a download. HttpClient.Timeout stops at the headers, so without this a server that
    /// stalls in the body holds the download forever.</summary>
    public static async Task<int> ReadOrStallAsync(this Stream input, Memory<byte> buffer, CancellationToken token, TimeSpan? stallTimeout = null)
    {
        var limit = stallTimeout ?? StallTimeout;
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(token);
        stalled.CancelAfter(limit);
        try { return await input.ReadAsync(buffer, stalled.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new HttpIOException(HttpRequestError.ResponseEnded, $"The server sent nothing for {limit.TotalSeconds:0.#} seconds.");
        }
    }
}
