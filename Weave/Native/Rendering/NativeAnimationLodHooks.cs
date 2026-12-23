using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using Weave.Core;
using static Weave.NativeAnimationLodCode;

namespace Weave;

internal sealed unsafe class NativeAnimationLodHooks : IDisposable
{
    private const string SampleSite = "80 BB FC 00 00 00 00 48 89 9C 24 A0 00 00 00 74 05 40 B5 01 EB 19 E8 ?? ?? ?? ?? 84 C0 75 05 40 B5 01 EB 0B 80 BB F8 00 00 00 00 40 0F 9E C5 0F B7 43 50 45 33 F6 40 88 AC 24 98 00 00 00 66 44 3B F0 0F 83";
    private const string FinishSite = "44 38 A3 FC 00 00 00 75 37 E8 ?? ?? ?? ?? 84 C0 74 2E 44 38 A3 F8 00 00 00 7E 25 48 8B 83 B8 00 00 00 44 39 A0 28 01 00 00 75 15 48 8B 8B 80 00 00 00 48 85 C9 74 09 E8 ?? ?? ?? ?? 84 C0 74 33 48 89 5F F8";
    private const string LookAtSite = "80 BB FC 00 00 00 00 75 12 E8 ?? ?? ?? ?? 84 C0 74 09 80 BB F8 00 00 00 00 7F 0B 0F 28 CE 48 8B CB E8 ?? ?? ?? ?? 48 83 C7 10 48 83 EE 01 75 C5";
    private readonly NativeAnimationLodHook? sample, finish, lookAt;

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct Entry
    {
        [FieldOffset(0)] internal nint Skeleton;
        [FieldOffset(8)] internal nint Owner;
        [FieldOffset(16)] internal nint Partials;
        [FieldOffset(24)] internal int State;
        [FieldOffset(28)] internal int Player;
    }

    private readonly Entry[] entries = GC.AllocateArray<Entry>(Mask + 1, pinned: true);
    private readonly int[] used = new int[200];
    private readonly AnimationLod[] players = new AnimationLod[200];
    private int count;
    private long frame;
    internal readonly int[] Enrolled = new int[5];
    internal long Skips, ForcedUpdates, NativeSkips, Samples;
    internal long ScanTicks, ScanFrames;

    internal NativeAnimationLodHooks(ISigScanner scanner, IPluginLog log)
    {
        static nint Gate(nint call) => call + 5 + *(int*)(call + 1);
        static nint Locate(ISigScanner scanner, string pattern)
        {
            var address = scanner.ScanText(pattern);
            var bytes = (byte*)address;
            var index = 0;
            foreach (var part in pattern.Split(' '))
            {
                if (part != "??" && bytes[index] != Convert.ToByte(part, 16))
                    throw new InvalidOperationException("Animation scheduling code has already been modified.");
                index++;
            }
            return address;
        }
        var start = Locate(scanner, SampleSite);
        var list = Locate(scanner, FinishSite);
        var ik = Locate(scanner, LookAtSite);
        if (Gate(start + 22) != Gate(list + 9) || Gate(list + 9) != Gate(ik + 9))
            throw new InvalidOperationException("Animation LOD checks disagree.");
        try
        {
            fixed (Entry* table = entries)
            {
                finish = new(list, 7, Build((nint)table, list + 0x1B), "Weave.AnimationFinish", log);
                lookAt = new(ik, 7, Build((nint)table, ik + 0x26), "Weave.AnimationLookAt", log);
                sample = new(start + 0x36, 8, Build((nint)table), "Weave.AnimationSample", log);
            }
        }
        catch { Dispose(); throw; }
    }

    internal bool Enabled => sample!.IsEnabled;

    internal void SetEnabled(bool enabled)
    {
        if (enabled == Enabled) return;
        if (enabled)
        {
            finish!.Enable();
            lookAt!.Enable();
            sample!.Enable();
        }
        else
        {
            sample!.Disable();
            lookAt!.Disable();
            finish!.Disable();
        }
    }

    internal void ResetStats()
    {
        Skips = ForcedUpdates = NativeSkips = Samples = ScanTicks = ScanFrames = 0;
    }

    internal void BeginFrame()
    {
        frame++;
        Array.Clear(Enrolled);
        for (var i = 0; i < count; i++)
        {
            ref var entry = ref entries[used[i]];
            players[entry.Player].Observe(entry.State is Sampled or Forced);
            switch (entry.State)
            {
                case Skipped: Skips++; break;
                case Forced: ForcedUpdates++; break;
                case NativeSkip: NativeSkips++; break;
                case Sampled: Samples++; break;
            }
            entry = default;
        }
        count = 0;
    }

    internal void Schedule(int player, long generation, nint owner, nint skeleton, nint partials, int interval)
    {
        var index = (int)((nuint)skeleton >> 8) & Mask;
        ref var entry = ref entries[index];
        if (entry.Skeleton != 0) return; 
        var skip = players[player].RequestSkip(frame, player, generation, owner, skeleton, partials, interval);
        used[count++] = index;
        Enrolled[interval]++;
        entry = new() { Owner = owner, Partials = partials, Player = player, State = skip ? Request : Watch, Skeleton = skeleton };
    }

    public void Dispose()
    {
        BeginFrame();
        sample?.Dispose();
        lookAt?.Dispose();
        finish?.Dispose();
        GC.KeepAlive(entries);
    }
}
