using Search.Infrastructure.Indexing;

namespace Search.Tests;

public class ElasticsearchHttpHandlerTests
{
    [Fact]
    public void UseDefaultConnect_removes_the_library_connect_callback()
    {
        using var handler = new SocketsHttpHandler { ConnectCallback = (_, _) => throw new NotSupportedException() };

        var result = ElasticsearchHttpHandler.UseDefaultConnect(handler, null!);

        Assert.Same(handler, result);
        Assert.Null(handler.ConnectCallback);
    }
}
