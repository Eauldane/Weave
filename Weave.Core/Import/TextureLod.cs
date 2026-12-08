namespace Weave.Core;

public static class TextureLod
{
    public static byte Select(byte configuration) => configuration == byte.MaxValue ? (byte)2 : configuration;
}
