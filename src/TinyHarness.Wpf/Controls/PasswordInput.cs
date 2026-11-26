using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace TinyHarness.Wpf.Controls;

/// <summary>公共密码显隐行为；密码仍由原生 PasswordBox 持有，隐藏时清除明文编辑副本。</summary>
public static class PasswordInput
{
    public static readonly DependencyProperty RevealEnabledProperty = DependencyProperty.RegisterAttached(
        "RevealEnabled", typeof(bool), typeof(PasswordInput), new PropertyMetadata(false, EnabledChanged));
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(Parts), typeof(PasswordInput));
    private static readonly DependencyPropertyKey HasPasswordPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "HasPassword", typeof(bool), typeof(PasswordInput), new PropertyMetadata(false));
    public static readonly DependencyProperty HasPasswordProperty = HasPasswordPropertyKey.DependencyProperty;

    public static bool GetRevealEnabled(DependencyObject target) => (bool)target.GetValue(RevealEnabledProperty);
    public static void SetRevealEnabled(DependencyObject target, bool value) => target.SetValue(RevealEnabledProperty, value);
    public static bool GetHasPassword(DependencyObject target) => (bool)target.GetValue(HasPasswordProperty);

    private sealed class Parts(PasswordBox owner)
    {
        public readonly PasswordBox Owner = owner;
        public TextBox? Visible;
        public ToggleButton? Eye;
        public FrameworkElement? Masked;
        public bool Syncing;

        public void Attach()
        {
            if (Visible is not null) Visible.TextChanged -= TextChanged;
            if (Eye is not null) { Eye.Checked -= VisibilityChanged; Eye.Unchecked -= VisibilityChanged; }
            Owner.ApplyTemplate();
            Visible = Owner.Template?.FindName("PART_VisiblePassword", Owner) as TextBox;
            Eye = Owner.Template?.FindName("PART_RevealButton", Owner) as ToggleButton;
            Masked = Owner.Template?.FindName("PART_ContentHost", Owner) as FrameworkElement;
            if (Visible is not null) Visible.TextChanged += TextChanged;
            if (Eye is not null) { Eye.Checked += VisibilityChanged; Eye.Unchecked += VisibilityChanged; }
            Hide(Owner);
            UpdatePassword();
        }

        public void UpdatePassword()
        {
            Owner.SetValue(HasPasswordPropertyKey, Owner.Password.Length > 0);
            if (Syncing || Eye?.IsChecked != true || Visible is null) return;
            Syncing = true;
            try { Visible.Text = Owner.Password; }
            finally { Syncing = false; }
        }

        private void TextChanged(object sender, TextChangedEventArgs e)
        {
            if (Syncing || Eye?.IsChecked != true || Visible is null) return;
            Syncing = true;
            try { Owner.Password = Visible.Text; }
            finally { Syncing = false; }
        }

        private void VisibilityChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Visible is null || Masked is null) return;
            Syncing = true;
            try
            {
                var show = Eye?.IsChecked == true;
                Visible.Text = show ? Owner.Password : "";
                Visible.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                Masked.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            }
            finally { Syncing = false; }
        }
    }

    private static void EnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not PasswordBox password) return;
        if (e.NewValue is true)
        {
            password.SetValue(StateProperty, new Parts(password));
            password.Loaded += Loaded;
            password.Unloaded += Unloaded;
            password.PasswordChanged += Changed;
            password.IsVisibleChanged += VisibleChanged;
            if (password.IsLoaded) ((Parts)password.GetValue(StateProperty)).Attach();
        }
        else
        {
            Hide(password);
            password.Loaded -= Loaded; password.Unloaded -= Unloaded;
            password.PasswordChanged -= Changed; password.IsVisibleChanged -= VisibleChanged;
            password.ClearValue(StateProperty);
        }
    }

    private static void Loaded(object sender, RoutedEventArgs e) => ((Parts)((PasswordBox)sender).GetValue(StateProperty)).Attach();
    private static void Unloaded(object sender, RoutedEventArgs e) => Hide((PasswordBox)sender);
    private static void Changed(object sender, RoutedEventArgs e) => ((Parts)((PasswordBox)sender).GetValue(StateProperty)).UpdatePassword();
    private static void VisibleChanged(object sender, DependencyPropertyChangedEventArgs e) { if (e.NewValue is false) Hide((PasswordBox)sender); }

    public static void Hide(PasswordBox password)
    {
        if (password.GetValue(StateProperty) is not Parts parts) return;
        if (parts.Eye is not null) parts.Eye.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        parts.Syncing = true;
        try
        {
            parts.Visible?.Clear();
            if (parts.Visible is not null) parts.Visible.Visibility = Visibility.Collapsed;
            if (parts.Masked is not null) parts.Masked.Visibility = Visibility.Visible;
        }
        finally { parts.Syncing = false; }
    }

    public static bool IsPresentationFocus(object sender, object? next) =>
        sender is PasswordBox password && next is DependencyObject target && (ReferenceEquals(target, password) ||
            target is Visual or System.Windows.Media.Media3D.Visual3D && password.IsAncestorOf(target));

    public static bool IsRevealEditor(object? source)
    {
        for (var current = source as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is PasswordBox) return true;
        return false;
    }
}
