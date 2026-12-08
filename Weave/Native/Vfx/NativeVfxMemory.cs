using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace Weave;

[StructLayout(LayoutKind.Explicit, Size = 0x120)]
internal struct NativeVfxOwner
{
    [FieldOffset(0x118)] internal uint Id;
    [FieldOffset(0x11C)] internal byte Kind;
}

internal static unsafe class NativeVfxMemory
{
    internal static nint CharacterOwner(NativeVfxOwner* parameters, GameObjectManager.ObjectArrays* table)
    {
        if (parameters == null || table == null || parameters->Id == uint.MaxValue) return 0;
        if (parameters->Kind == 2)
            return parameters->Id >= table->IndexSorted.Length ? 0 : (nint)NativeActorMemory.AtIndex(table, (int)parameters->Id);
        if (parameters->Kind is not (0 or 4) || parameters->Id == 0xE0000000) return 0;
        for (var index = 0; index < table->IndexSorted.Length; index++)
        {
            var actor = NativeActorMemory.AtIndex(table, index);
            if (actor == null || actor->EntityId != parameters->Id) continue;
            return parameters->Kind == 0 ? (nint)actor : (nint)NativeActorMemory.AtIndex(table, index + 1);
        }
        return 0;
    }
    private static nint SoundInstance(nint sound)
    {
        if (sound == 0 || !(*(float*)(sound + 0x254) >= 0)) return 0;
        var intermediate = *(nint*)(sound + 0x1F8);
        return intermediate == 0 || (*(ushort*)(intermediate + 0x4A8) & 0x2000) == 0
            ? 0 : intermediate;
    }
    internal static nint SoundListener(nint sound)
    {
        var instance = SoundInstance(sound); return instance == 0 ? 0 : *(nint*)(instance + 0x270);
    }
    internal static nint SoundDocument(nint sound)
    {
        var instance = SoundInstance(sound); return instance == 0 ? 0 : *(nint*)(instance + 0x208);
    }
    internal static nint ListenerActor(nint listener)
        => listener == 0 ? 0 : (*(delegate* unmanaged<nint, nint>**)listener)[1](listener);
    internal static nint ListenerModel(nint listener) => listener == 0 ? 0 : *(nint*)(listener + 8);
}
