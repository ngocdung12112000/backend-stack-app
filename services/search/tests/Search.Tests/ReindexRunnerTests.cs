using Search.Application.Reindex;
using Search.Domain;

namespace Search.Tests;

public class ReindexRunnerTests
{
    private sealed class FakeSource(params SnapshotPage[] pages) : IProductSource
    {
        private int _next;
        public Exception? FailWith { get; init; }

        public Task<SnapshotPage> GetPageAsync(Guid? after, CancellationToken ct) =>
            _next < pages.Length ? Task.FromResult(pages[_next++]) : throw FailWith ?? new InvalidOperationException("no more pages");
    }

    private sealed class FakeRebuild : IIndexRebuild
    {
        public List<string> Calls { get; } = [];
        public Task<string> BeginAsync(CancellationToken ct) { Calls.Add("begin"); return Task.FromResult("products-v2"); }
        public Task LoadAsync(string index, IReadOnlyList<ProductSnapshot> products, CancellationToken ct) { Calls.Add($"load {index} {products.Count}"); return Task.CompletedTask; }
        public Task PromoteAsync(string index, CancellationToken ct) { Calls.Add($"promote {index}"); return Task.CompletedTask; }
        public Task AbortAsync(string index, CancellationToken ct) { Calls.Add($"abort {index}"); return Task.CompletedTask; }
    }

    private static SnapshotPage Page(int count, bool last, long? total = null) =>
        new(Enumerable.Range(0, count).Select(_ => Samples.Snapshot()).ToList(), last ? null : Guid.NewGuid(), total);

    private readonly FakeRebuild _rebuild = new();
    private readonly List<(long Indexed, long Total)> _progress = [];

    private Task Run(IProductSource source, Action? onProgress = null) =>
        new ReindexRunner(source, _rebuild).RunAsync((indexed, total, _) =>
        {
            _progress.Add((indexed, total));
            onProgress?.Invoke();
            return Task.CompletedTask;
        }, CancellationToken.None);

    [Fact]
    public async Task LoadsEveryPage_ThenPromotes()
    {
        await Run(new FakeSource(Page(2, last: false, total: 3), Page(1, last: true)));

        _rebuild.Calls.Should().Equal("begin", "load products-v2 2", "load products-v2 1", "promote products-v2");
        _progress.Should().ContainInOrder((2L, 3L), (3L, 3L));
    }

    [Fact]
    public async Task SourceFailure_AbortsAndNeverPromotes()
    {
        var source = new FakeSource(Page(2, last: false, total: 3)) { FailWith = new HttpRequestException("catalog is down") };

        await FluentActions.Awaiting(() => Run(source)).Should().ThrowAsync<HttpRequestException>();

        _rebuild.Calls.Should().Equal("begin", "load products-v2 2", "abort products-v2");
    }

    [Fact]
    public async Task EmptyCatalog_DoesNotReplaceTheIndex()
    {
        await FluentActions.Awaiting(() => Run(new FakeSource(Page(0, last: true, total: 0))))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*no published products*");

        _rebuild.Calls.Should().Equal("begin", "abort products-v2");
    }

    [Fact]
    public async Task LosingTheLockBeforeThePromote_Aborts()
    {
        var calls = 0;
        var run = () => Run(new FakeSource(Page(1, last: true, total: 1)), () =>
        {
            if (++calls == 2) throw new InvalidOperationException("lock lost"); // the check right before the promote
        });

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("lock lost");

        _rebuild.Calls.Should().NotContain("promote products-v2").And.Contain("abort products-v2");
    }
}
