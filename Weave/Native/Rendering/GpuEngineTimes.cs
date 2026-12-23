using System.Runtime.InteropServices;

namespace Weave;

internal sealed unsafe partial class GpuEngineTimes(int processId) : IDisposable
{
    private const uint MoreData = 0x800007D2;
    private readonly string prefix = $"pid_{processId}_";
    private nint query, counter;
    private byte[] buffer = [];

    [StructLayout(LayoutKind.Sequential)]
    private struct RawCounter
    {
        internal uint Status, TimeLow, TimeHigh;
        internal long FirstValue, SecondValue;
        internal uint Count;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Item
    {
        internal char* Name;
        internal RawCounter Value;
    }

    [LibraryImport("pdh.dll")]
    private static partial uint PdhOpenQueryW(nint source, nuint data, out nint query);
    [LibraryImport("pdh.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PdhAddEnglishCounterW(nint query, string path, nuint data, out nint counter);
    [LibraryImport("pdh.dll")]
    private static partial uint PdhCollectQueryData(nint query);
    [LibraryImport("pdh.dll")]
    private static partial uint PdhGetRawCounterArrayW(nint counter, ref uint size, out uint count, byte* items);
    [LibraryImport("pdh.dll")]
    private static partial uint PdhCloseQuery(nint query);

    internal Dictionary<string, long> Read()
    {
        var engines = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (query == 0)
        {
            if (PdhOpenQueryW(0, 0, out query) != 0) return engines;
            if (PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Running Time", 0, out counter) != 0) return engines;
        }
        if (counter == 0 || PdhCollectQueryData(query) != 0) return engines;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var size = (uint)buffer.Length;
            fixed (byte* bytes = buffer)
            {
                var status = PdhGetRawCounterArrayW(counter, ref size, out var count, bytes);
                if (status == MoreData)
                {
                    buffer = new byte[size];
                    continue;
                }
                if (status != 0) break;
                var items = (Item*)bytes;
                for (var i = 0; i < count; i++)
                {
                    ref var item = ref items[i];
                    if (item.Value.Status > 1 || item.Name == null) continue;
                    var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(item.Name);
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith("_engtype_3D", StringComparison.OrdinalIgnoreCase))
                        engines[name.ToString()] = item.Value.FirstValue;
                }
                break;
            }
        }
        return engines;
    }

    public void Dispose()
    {
        if (query != 0) PdhCloseQuery(query);
        query = counter = 0;
    }
}
