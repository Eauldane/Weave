using System.Reflection.PortableExecutable;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Iced.Intel;

namespace Weave;

internal sealed class NativeFaceMaterialHook : IDisposable
{
    private readonly AsmHook hook;

    internal NativeFaceMaterialHook(ISigScanner scanner)
    {
        var address = scanner.ScanText(NativeShaderSignatures.FaceMaterial);
        using var image = new PEReader(File.OpenRead(scanner.Module.FileName));
        var rva = checked((int)(address - scanner.Module.BaseAddress));
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(image.GetSectionData(rva).GetContent(0, 11).ToArray()));
        decoder.Decode(out var resource); decoder.Decode(out var shader);
        var code = NativeFaceMaterialCode.Build(unchecked((int)resource.MemoryDisplacement64), unchecked((int)shader.MemoryDisplacement64));
        hook = new(address, code, "Weave.FaceMaterial", AsmHookBehaviour.DoNotExecuteOriginal);
        try { hook.Enable(); } catch { hook.Dispose(); throw; }
    }
    public void Dispose() => hook.Dispose();
}
