using System.Collections.Concurrent;

namespace Weave.Core;

public sealed class ResourceSnapshotRetirement(ResourceRequestRouter router, Action<long> cleanup)
{
    private readonly ConcurrentDictionary<long, Lazy<Task<ResourceGenerationRetirement>>> pending = [];

    public Task<ResourceGenerationRetirement> Retire(long revision)
        => pending.GetOrAdd(revision, key => new(() => Task.Run(async () =>
        {
            var result = await router.Lifetimes.Close(key).ConfigureAwait(false);
            if (result.Retired) { cleanup(key); router.ForgetGeneration(key); }
            return result;
        }))).Value;
}
