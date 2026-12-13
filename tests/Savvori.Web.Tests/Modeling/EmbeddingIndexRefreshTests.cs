using Microsoft.Extensions.DependencyInjection;
using Savvori.WebApi.Modeling;

namespace Savvori.Web.Tests.Modeling;

public class EmbeddingIndexRefreshTests : IDisposable
{
    private readonly PipelineHost _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Rebuild_over_more_than_one_page_yields_every_entry()
    {
        const int total = 1200;
        var ids = new List<Guid>();
        for (var i = 0; i < total; i++)
        {
            var chain = i % 2 == 0 ? _h.ChainA : _h.ChainB;
            var id = _h.AddProduct(chain, $"Produto {i}");
            _h.SetEmbedding(id, [1f + i, 2f, 3f, 4f]);
            ids.Add(id);
        }

        var index = _h.Services.GetRequiredService<EmbeddingIndex>();
        var snapshot = await index.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal(total, snapshot.Count);
        Assert.Equal(ids.OrderBy(x => x), snapshot.Entries.Select(e => e.StoreProductId).OrderBy(x => x));

        // A second refresh with nothing new changes nothing.
        var again = await index.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(total, again.Count);
    }
}
