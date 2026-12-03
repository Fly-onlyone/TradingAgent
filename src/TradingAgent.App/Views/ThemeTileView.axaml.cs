using Avalonia.Controls;

namespace TradingAgent.App.Views;

/// <summary>The picture of one theme, shared by the header's theme selector and the Settings page.</summary>
/// <remarks>
/// It holds no button: each selector wraps it in its own, because the two run the choice differently
/// (see <see cref="MainWindow"/>).
/// </remarks>
public sealed partial class ThemeTileView : UserControl
{
    public ThemeTileView()
    {
        InitializeComponent();
    }
}
