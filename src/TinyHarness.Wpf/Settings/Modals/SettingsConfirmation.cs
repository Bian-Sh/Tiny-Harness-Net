using System.Windows;

namespace TinyHarness.Wpf.Settings;

public enum ModalMessageType { Info, Warning, Error }

public static class SettingsConfirmation
{
    public static Task<bool> ShowAsync(FrameworkElement source, string title, string text, string? action = null)
    {
        var owner = Window.GetWindow(source);
        if (owner?.IsVisible != true) return Task.FromResult(false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AppModalWindow? window = null;
        var confirmed = false;
        var content = new AppMessageView(title, text, ModalMessageType.Warning, MessageBoxButton.OKCancel, result =>
        {
            confirmed = result == MessageBoxResult.OK;
            window!.Close();
        }, MessageBoxResult.Cancel, positiveText: action, contentIconType: ModalMessageType.Warning, isDestructive: true);
        window = new AppModalWindow(owner, content, 420, 360, true);
        window.Closed += (_, _) => completion.TrySetResult(confirmed);
        window.ShowOwned();
        return completion.Task;
    }
}
