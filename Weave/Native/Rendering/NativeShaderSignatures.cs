namespace Weave;

internal static class NativeShaderSignatures
{
    public const string RenderCharacter = "40 55 53 57 41 57 48 8D 6C 24 ?? 48 81 EC ?? ?? ?? ?? 44 0F 29 94 24 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 45 ?? 0F B6 81 88 00 00 00 41 8B D8";
    public const string UpdateModelIndices = "4C 8B DC 41 55 48 83 EC ?? 83 61 28 DF 49 89 5B ?? 49 89 6B ?? 49 89 73 ?? 49 89 7B ?? 48 8B F9";
    public const string CleanupModel = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 48 8B 91 20 01 00 00 33 ED 48 8B D9";
    public const string Material = "E8 ?? ?? ?? ?? 40 38 75 ?? 74 ?? 8B 45";
    public const string Mesh = "E8 ?? ?? ?? ?? 41 8B 4E ?? 8B C1";
    public const string QueueModel = "45 85 C0 0F 84 ?? ?? ?? ?? 41 54 41 55 48 83 EC 38 4C 8B EA 48 89 5C 24 ?? 41 0F B6 D1";
    public const string ColorTable = "E8 ?? ?? ?? ?? 49 89 04 ?? 49 83 C5";
    public const string FaceMaterial = "48 8B 41 ?? 4C 39 88 ?? ?? ?? ??";
}
