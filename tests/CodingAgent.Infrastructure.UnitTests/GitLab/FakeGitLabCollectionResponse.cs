using NGitLab;

namespace CodingAgent.Infrastructure.UnitTests.GitLab;

/// <summary>
/// Concrete subclass of the abstract <see cref="GitLabCollectionResponse{T}"/> that yields the given items in the
/// given order.
/// </summary>
internal sealed class FakeGitLabCollectionResponse<T>(params T[] items) : GitLabCollectionResponse<T>
{
    public override IEnumerator<T> GetEnumerator() =>
        ((IEnumerable<T>)items).GetEnumerator();

    public override async IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.Yield();
        }
    }
}
