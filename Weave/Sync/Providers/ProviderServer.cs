using System.Collections.Immutable;
using CommonSync.Contracts;

namespace CommonSync.Providers;

public interface IProviderDispatcher
{
    bool IsFrameworkThread { get; }
    void Post(Action action);
}
public interface IProviderBackend<TActor> where TActor : class
{
    TActor? FindActor(ushort index);
    bool IsCurrent(TActor actor);
    CaptureResult Capture(TActor actor, ImmutableArray<ushort> requested);
    Task<ApplyResult> Release(string owner);
}
public interface IResourceProviderBackend<TActor> : IProviderBackend<TActor> where TActor : class
{
    LocalResourceCapture Capture(TActor actor);
    Task<ApplyResult> Stage(TActor actor, ulong generation, string owner, LocalResourceBinding binding, Func<ulong> currentGeneration, CancellationToken token);
    Task<ApplyResult> Apply(TActor actor, ulong generation, string owner, LocalApply apply, Func<ulong> currentGeneration, CancellationToken token);
    Task<ApplyResult> Redraw(TActor actor, ulong generation, string owner, ulong requestId, Func<ulong> currentGeneration, CancellationToken token);
}
public interface IAppearanceProviderBackend<TActor> : IProviderBackend<TActor> where TActor : class
{
    Task<ApplyResult> Apply(TActor actor, ulong generation, string owner, LocalApply apply, Func<ulong> currentGeneration, CancellationToken token);
}
public class ProviderServer<TActor>(ProviderRegistration registration, IProviderDispatcher dispatcher, IProviderBackend<TActor> backend, ImmutableArray<ModuleId> modules) : IDisposable where TActor : class
{
    private sealed class Lease(ProviderScope scope, string name, ushort index, ulong generation, TActor actor)
    {
        internal readonly ProviderScope Scope = scope;
        internal readonly string Name = name;
        internal readonly ushort Index = index;
        internal readonly ulong Generation = generation;
        internal readonly TActor Actor = actor;
        internal readonly CancellationTokenSource Cancellation = new();
        internal ulong RequestId;
        internal long Operation;
        internal bool Busy, Releasing, Retired, NotifyRelease;
    }
    private readonly Dictionary<(Guid Scope, string Name), Lease> leases = [];
    private readonly HashSet<(Guid Scope, string Name)> retiredNames = [];
    private bool disposed;
    private long operation;
    public event Action<string, ulong, byte[]>? ApplicationCompleted;
    public event Action<Exception>? Diagnostic;

    internal bool HasOverride(ushort index) => leases.Values.Any(lease =>
        !lease.Retired && lease.Index == index && backend.IsCurrent(lease.Actor));

    public void Invalidate(ProviderScope scope)
    {
        foreach (var lease in leases.Values.Where(l => ReferenceEquals(l.Scope, scope) && !l.Retired).ToArray())
            if (!lease.Releasing || !lease.Busy) StartRelease(lease, false);
    }
    public byte[] Capture(ushort index, ulong generation, byte[] requestedModules)
    {
        try
        {
            Check(index, generation);
            var requested = ProviderCodec.DecodeModuleIds(requestedModules);
            if (requested.Any(id => !modules.Contains((ModuleId)id)))
                return ProviderCodec.Encode(new CaptureResult(0, CaptureOutcome.Invalid, null, [new((ushort)modules[0], IssueCode.UnsupportedFeature, "Module is outside the provider domain.")]));
            if (backend is IResourceProviderBackend<TActor>) return ProviderCodec.Encode(new CaptureResult(0, CaptureOutcome.Unavailable, null, [new(6, IssueCode.ResourceExchangeRequired, "Use CaptureResources.")]));
            var actor = backend.FindActor(index) ?? throw new ActorAbsentException();
            return ProviderCodec.Encode(backend.Capture(actor, requested));
        }
        catch (Exception exception) { return ProviderCodec.Encode(new CaptureResult(0, CaptureOutcome.Unavailable, null, [Problem(exception)])); }
    }
    public byte[] CaptureResources(ushort index, ulong generation)
    {
        try
        {
            Check(index, generation);
            var actor = backend.FindActor(index) ?? throw new ActorAbsentException();
            return ProviderCodec.Encode(ResourceBackend().Capture(actor));
        }
        catch (Exception exception) { return ProviderCodec.Encode(new LocalResourceCapture(CaptureOutcome.Unavailable, 0, [], null, [Problem(exception)])); }
    }
    public byte[] Bind(ushort index, ulong generation, string name, byte[] payload)
    {
        ulong request = 0;
        try
        {
            var binding = ProviderCodec.DecodeBinding(payload); request = binding.RequestId;
            ProviderDomainDocument.Decode(binding.Document, [ModuleId.Resources, ModuleId.Metadata]);
            var lease = Admit(index, generation, name, request);
            return Start(lease, () => ResourceBackend().Stage(lease.Actor, generation, lease.Scope.Owner(name), binding, () => registration.ActorGeneration(lease.Scope, index), lease.Cancellation.Token));
        }
        catch (Exception exception) { return Encode(Result(request, Outcome(exception), Problem(exception))); }
    }
    public byte[] Apply(ushort index, ulong generation, string name, byte[] payload)
    {
        ulong request = 0;
        try
        {
            var apply = ProviderCodec.DecodeApply(payload); request = apply.RequestId;
            ProviderDomainDocument.Decode(apply.Document, modules);
            var lease = Admit(index, generation, name, request);
            return Start(lease, () => backend is IAppearanceProviderBackend<TActor> appearance
                ? appearance.Apply(lease.Actor, generation, lease.Scope.Owner(name), apply, () => registration.ActorGeneration(lease.Scope, index), lease.Cancellation.Token)
                : ResourceBackend().Apply(lease.Actor, generation, lease.Scope.Owner(name), apply, () => registration.ActorGeneration(lease.Scope, index), lease.Cancellation.Token));
        }
        catch (Exception exception) { return Encode(Result(request, Outcome(exception), Problem(exception))); }
    }
    public byte[] Redraw(ushort index, ulong generation, string name, ulong request)
    {
        try
        {
            var lease = Admit(index, generation, name, request);
            return Start(lease, () => ResourceBackend().Redraw(lease.Actor, generation, lease.Scope.Owner(name), request, () => registration.ActorGeneration(lease.Scope, index), lease.Cancellation.Token));
        }
        catch (Exception exception) { return Encode(Result(request, Outcome(exception), Problem(exception))); }
    }
    public byte[] Release(string name)
    {
        try
        {
            var scope = CurrentScope(); ArgumentException.ThrowIfNullOrWhiteSpace(name);
            retiredNames.Add((scope.Namespace, name));
            if (!leases.TryGetValue((scope.Namespace, name), out var lease)) return Encode(Result(0, ApplyOutcome.Released));
            if (lease.Retired) return Encode(Result(lease.RequestId, ApplyOutcome.Released));
            if (lease.Releasing && lease.Busy)
            {
                lease.NotifyRelease = true;
                return Encode(Result(lease.RequestId, ApplyOutcome.Submitted));
            }
            return StartRelease(lease, true);
        }
        catch (Exception exception) { return Encode(Result(0, Outcome(exception), Problem(exception))); }
    }
    private Lease Admit(ushort index, ulong generation, string name, ulong request)
    {
        var scope = Check(index, generation); ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (request == 0) throw new InvalidDataException("Request ID must be nonzero.");
        var key = (scope.Namespace, name);
        if (retiredNames.Contains(key)) throw new OwnershipException();
        if (!leases.TryGetValue(key, out var lease))
        {
            var actor = backend.FindActor(index) ?? throw new ActorAbsentException();
            lease = new(scope, name, index, generation, actor); leases.Add(key, lease);
        }
        if (lease.Index != index || lease.Generation != generation || !backend.IsCurrent(lease.Actor)) throw new OwnershipException();
        if (lease.Releasing || lease.Retired) throw new OwnershipException();
        if (lease.Busy) throw new BusyException();
        lease.RequestId = request; return lease;
    }
    private ProviderScope Check(ushort index, ulong generation)
    {
        var scope = CurrentScope();
        if (generation == 0 || registration.ActorGeneration(scope, index) != generation) throw new ActorAbsentException();
        return scope;
    }
    private ProviderScope CurrentScope()
    {
        if (disposed || !dispatcher.IsFrameworkThread || registration.Scope is not { } scope) throw new ProviderUnavailableException();
        return scope;
    }
    private byte[] StartRelease(Lease lease, bool notify)
    {
        if (lease.Retired) return Encode(Result(lease.RequestId, ApplyOutcome.Released));
        if (lease.Releasing && lease.Busy) return Encode(Result(lease.RequestId, ApplyOutcome.Submitted));
        lease.Releasing = true;
        lease.NotifyRelease = notify;
        lease.Cancellation.Cancel(); retiredNames.Add((lease.Scope.Namespace, lease.Name));
        return Start(lease, () => backend.Release(lease.Scope.Owner(lease.Name)), notify);
    }
    private byte[] Start(Lease lease, Func<Task<ApplyResult>> call, bool notify = true)
    {
        var sequence = lease.Operation = ++operation; lease.Busy = true;
        Task<ApplyResult> task;
        try { task = call(); }
        catch (Exception exception) { task = Task.FromResult(Result(lease.RequestId, ApplyOutcome.Retryable, new(6, IssueCode.NativeRejection, exception.Message))); }
        if (task.IsCompletedSuccessfully)
        {
            if (lease.Operation != sequence) return Encode(Result(lease.RequestId, ApplyOutcome.Cancelled));
            if (!lease.Releasing && (!registration.IsCurrent(lease.Scope) || registration.ActorGeneration(lease.Scope, lease.Index) != lease.Generation || !backend.IsCurrent(lease.Actor)))
            { StartRelease(lease, false); return Encode(Result(lease.RequestId, ApplyOutcome.Cancelled)); }
            var result = Finish(lease, task.Result); return Encode(result);
        }
        _ = Observe(task, lease, sequence, notify);
        return Encode(Result(lease.RequestId, ApplyOutcome.Submitted));
    }
    private async Task Observe(Task<ApplyResult> task, Lease lease, long sequence, bool notify)
    {
        ApplyResult result;
        try { result = await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { result = Result(lease.RequestId, ApplyOutcome.Cancelled); }
        catch (Exception exception) { result = Result(lease.RequestId, ApplyOutcome.Retryable, new(6, IssueCode.NativeRejection, exception.Message)); }
        try
        {
            dispatcher.Post(() =>
            {
                if (lease.Operation != sequence) return;
                var finished = Finish(lease, result);
                if (!registration.IsCurrent(lease.Scope) || disposed) return;
                if (!lease.Releasing && (registration.ActorGeneration(lease.Scope, lease.Index) != lease.Generation || !backend.IsCurrent(lease.Actor)))
                {
                    StartRelease(lease, false);
                    if (notify) ApplicationCompleted?.Invoke(lease.Name, lease.RequestId, Encode(Result(lease.RequestId, ApplyOutcome.Cancelled)));
                    return;
                }
                if (notify || lease.Releasing && lease.NotifyRelease)
                    ApplicationCompleted?.Invoke(lease.Name, lease.RequestId, Encode(finished));
            });
        }
        catch (Exception exception) { Diagnostic?.Invoke(exception); }
    }
    private static ApplyResult Finish(Lease lease, ApplyResult result)
    {
        lease.Busy = false;
        if (lease.Releasing && result.Outcome == ApplyOutcome.Released) { lease.Retired = true; lease.Cancellation.Dispose(); }
        return result with { RequestId = lease.RequestId };
    }
    private static byte[] Encode(ApplyResult result) => ProviderCodec.Encode(result);
    private ApplyResult Result(ulong request, ApplyOutcome outcome, Issue? issue = null)
        => new(request, outcome, modules.Select(m => new ModuleResult((ushort)m, outcome, [])).ToImmutableArray(), issue is { } problem ? [problem] : []);
    private sealed class ActorAbsentException : Exception;
    private sealed class BusyException : Exception;
    private sealed class OwnershipException : Exception;
    private sealed class ProviderUnavailableException : Exception;
    private static ApplyOutcome Outcome(Exception exception) => exception is NotSupportedException ? ApplyOutcome.Unsupported
        : exception is BusyException or ActorAbsentException or ProviderUnavailableException or InvalidOperationException ? ApplyOutcome.Retryable : ApplyOutcome.Rejected;
    private Issue Problem(Exception exception) => new((ushort)modules[0], exception switch
    {
        ActorAbsentException => IssueCode.ActorAbsent,
        BusyException => IssueCode.Busy,
        OwnershipException => IssueCode.OwnershipConflict,
        ProviderUnavailableException => IssueCode.ProviderUnavailable,
        NotSupportedException => IssueCode.UnsupportedFeature,
        ObjectDisposedException => IssueCode.ProviderUnavailable,
        InvalidOperationException => IssueCode.NativeRejection,
        _ => IssueCode.InvalidData,
    }, exception switch
    {
        ActorAbsentException => "Actor generation is unavailable.", BusyException => "A resource operation is pending.",
        OwnershipException => "Lease belongs to another target or is retired.", ProviderUnavailableException => "Provider is unavailable.", _ => exception.Message,
    });
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        foreach (var lease in leases.Values.Where(l => !l.Retired).ToArray())
            if (!lease.Releasing || !lease.Busy) StartRelease(lease, false);
    }
    private IResourceProviderBackend<TActor> ResourceBackend() => backend as IResourceProviderBackend<TActor> ?? throw new NotSupportedException("Resource exchange is unavailable for this domain.");
}
