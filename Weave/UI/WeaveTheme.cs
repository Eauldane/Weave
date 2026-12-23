using ElezenTools.UI;

namespace Weave;

internal sealed class WeaveTheme
{
    private static readonly ModernPalette Palette = ModernPalette.Default with
    {
        Accent = new(0.31f, 0.79f, 0.69f, 1), CompactBg = new(0.045f, 0.065f, 0.065f, 1),
        TitleBg = new(0.045f, 0.07f, 0.065f, 1), TitleBgActive = new(0.065f, 0.14f, 0.125f, 1),
        Button = new(0.14f, 0.18f, 0.18f, 1), ButtonHovered = new(0.20f, 0.27f, 0.25f, 1), ButtonActive = new(0.18f, 0.34f, 0.29f, 1),
        TabActive = new(0.12f, 0.34f, 0.29f, 1), TabHovered = new(0.18f, 0.44f, 0.37f, 1),
    };
    private IDisposable? scope;

    internal void Push()
    {
        scope = ModernTheme.Push(Palette);
        ModernWindowStyle.PushTitleBar();
    }

    internal void Pop()
    {
        ModernWindowStyle.PopTitleBar();
        scope?.Dispose();
        scope = null;
    }
}
