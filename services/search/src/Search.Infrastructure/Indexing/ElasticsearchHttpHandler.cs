using Elastic.Transport;

namespace Search.Infrastructure.Indexing;

public static class ElasticsearchHttpHandler
{
    /// <summary>
    /// Elastic.Transport 2.0.1 connects through its own TCP keep-alive callback, which connects one socket by host name.
    /// Linux does not support that (PlatformNotSupportedException), so no request from a container gets through.
    /// This keeps the library's handler and lets .NET open the connection.
    /// </summary>
    public static HttpMessageHandler UseDefaultConnect(HttpMessageHandler handler, BoundConfiguration _)
    {
        if (handler is SocketsHttpHandler sockets) sockets.ConnectCallback = null;
        return handler;
    }
}
