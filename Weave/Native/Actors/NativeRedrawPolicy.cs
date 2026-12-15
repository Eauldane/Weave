namespace Weave;

internal static class NativeRedrawPolicy
{
    internal static bool Direct(int index, bool loggedIn, bool gpose)
        => !loggedIn && index is >= 200 and < 208
            || gpose && index is >= 201 and < 243;
}
