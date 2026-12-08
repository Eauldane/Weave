namespace Weave;

internal static class NativeScreenSignatures
{
    public const string Render = "E8 ?? ?? ?? ?? 49 8B 4C 24 ?? 8B 51 04";
    public const string GetCharacter = "E8 ?? ?? ?? ?? 44 0F B6 C3 40 0F B6 D7 48 8D 88";
}
