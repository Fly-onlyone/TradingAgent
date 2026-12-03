using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Xunit;

namespace TradingAgent.App.Tests;

internal static class Presses
{
    /// <summary>Presses a button the way a script that drives the real app does: through its automation peer.</summary>
    /// <remarks>
    /// This runs the whole of the button's click, its <c>Click</c> handlers and then its command, in
    /// the order a pointer press runs them. Raising <c>Button.ClickEvent</c> by hand runs the
    /// handlers only and would not notice a command that never runs.
    /// </remarks>
    public static void Press(this Button button)
    {
        var invoke = ControlAutomationPeer.CreatePeerForElement(button).GetProvider<IInvokeProvider>();
        Assert.NotNull(invoke);
        invoke.Invoke();
    }
}
