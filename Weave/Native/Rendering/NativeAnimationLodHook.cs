using System.ComponentModel;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Memory;
using Dalamud.Plugin.Services;

namespace Weave;

internal sealed unsafe partial class NativeAnimationLodHook(nint address, int instructionLength, byte[] code,
    string name, IPluginLog log) : IDisposable
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int FlushInstructionCache(nint process, nint address, nuint size);

    private readonly byte[] original = new ReadOnlySpan<byte>((void*)address, instructionLength).ToArray();
    private readonly AsmHook hook = new(address, code, name, AsmHookBehaviour.ExecuteFirst);
    private byte[]? installed;
    private ReadOnlySpan<byte> Code => new((void*)address, original.Length);
    internal bool IsEnabled => hook.IsEnabled;

    internal void Enable()
    {
        try { hook.Enable(); }
        finally { installed ??= Code.ToArray(); }
    }

    internal void Disable() => hook.Disable();

    public void Dispose()
    {
        if (hook.IsDisposed) return;
        hook.Dispose();
        if (installed is null || Code.SequenceEqual(original)) return;
        if (!Code.SequenceEqual(installed))
        {
            log.Warning("Another patch changed {Hook}. Leaving its code untouched.", name);
            return;
        }
        try
        {
            var previous = MemoryHelper.ChangePermission(address, original.Length, MemoryProtection.ExecuteReadWrite);
            try
            {
                MemoryHelper.WriteRaw(address, original);
                if (FlushInstructionCache(-1, address, (nuint)original.Length) == 0)
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            finally { MemoryHelper.ChangePermission(address, original.Length, previous); }
        }
        catch (Exception error) { log.Error(error, "Could not restore the original instruction for {Hook}.", name); }
    }
}
