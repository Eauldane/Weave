namespace Weave;

internal static class NativeResourceSignatures
{
    public const string RegisterLod = "48 89 54 24 10 48 83 EC 28 80 7A 78 00 75 ?? 48 81 C1 F8 16 00 00";
    public const string UnregisterLod = "48 89 5C 24 08 57 48 83 EC 20 48 8B 81 F8 16 00 00 48 8B DA 48 8B F9";
    public const string SelectLod = "48 89 5C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B 01 41 8B F0 0F B6 DA 48 8B F9 FF 50 20";
    public const string TextureLodUpdate = "48 89 5C 24 10 56 48 83 EC 20 44 0F B6 81 04 01 00 00 48 8B F2 48 8B D9 41 F6 C0 01";
    public const string ResourceUpdateLock = "40 53 55 41 55 48 83 EC 30 48 8B D9 48 83 C1 30 FF 15 ?? ?? ?? ?? B8 01 00 00 00 33 ED 87 43 58";
    public const string LoadMdlVertex = "E8 ?? ?? ?? ?? 48 89 84 F3 98 01 00 00 48 85 C0 74 ?? 44 0F B6";
    public const string GetSync = "E8 ?? ?? ?? ?? 48 8B C8 8B C3 F0 0F C0 81";
    public const string GetAsync = "E8 ?? ?? ?? ?? 48 8B D8 EB ?? F0 FF 83 ?? ?? 00 00";
    public const string IncRef = "E8 ?? ?? ?? ?? 0F B6 43 1B";
    public const string DestroyResource = "48 89 5C 24 ?? 57 48 83 EC ?? 48 8D 05 ?? ?? ?? ?? 48 8B D9 48 89 01 B8";
    public const string ReadFile = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 57 41 54 41 55 41 56 41 57 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 63 42";
    public const string ReadSqPack = "40 56 41 56 48 83 EC ?? 0F BE 02";
    public const string CheckFileState = "E8 ?? ?? ?? ?? 48 85 C0 74 ?? 4C 8B C8 44 0F B6 C5";
    public const string LoadTexLocal = "48 89 5C 24 ?? 48 89 6C 24 ?? 48 89 74 24 ?? 48 89 7C 24 ?? 41 56 48 83 EC ?? 49 8B E8 44 88 4C 24";
    public const string LoadMdlLocal = "48 89 5C 24 ?? 55 56 57 41 54 41 55 41 56 41 57 48 8D 6C 24 ?? 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 45 ?? 48 8B 72 ?? 4C 8B EA";
    public const string LoadMdlExternal = "E8 ?? ?? ?? ?? EB ?? B0 F1";
    public const string LodConfig = "48 8B 05 ?? ?? ?? ?? B3";
    public const string TexOnLoad = "40 53 55 41 54 41 55 41 56 41 57 48 81 EC ?? ?? ?? ?? 48 8B D9";
    public const string TexUpdateCategory = "0F B7 41 ?? FF C8";
    public const string ScdOnLoad = "40 56 57 41 54 48 81 EC ?? ?? ?? ?? 80 3A ?? 45 0F B6 E0 48 8B F2 48 8B F9 75 ?? 83 BA ?? ?? ?? ?? ?? 72 ?? 48 8B 01 FF 90 ?? ?? ?? ?? 3C";
    public const string LoadScdLocal = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 8B 79 ?? 48 8B DA 8B D7";
}
