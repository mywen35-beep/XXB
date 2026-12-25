using System.Windows;
using System.Windows.Controls;

namespace XXB.Desktop.Controls;

internal static class PasswordBoxHelper
{
    public static readonly DependencyProperty BindPasswordProperty =
        DependencyProperty.RegisterAttached(
            "BindPassword",
            typeof(bool),
            typeof(PasswordBoxHelper),
            new PropertyMetadata(false, OnBindPasswordChanged));

    public static readonly DependencyProperty BoundPasswordProperty =
        DependencyProperty.RegisterAttached(
            "BoundPassword",
            typeof(string),
            typeof(PasswordBoxHelper),
            new FrameworkPropertyMetadata(
                string.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnBoundPasswordChanged));

    public static readonly DependencyProperty UpdatingPasswordProperty =
        DependencyProperty.RegisterAttached(
            "UpdatingPassword",
            typeof(bool),
            typeof(PasswordBoxHelper),
            new PropertyMetadata(false));

    public static readonly DependencyProperty RequireAdminOnFocusProperty =
        DependencyProperty.RegisterAttached(
            "RequireAdminOnFocus",
            typeof(bool),
            typeof(PasswordBoxHelper),
            new PropertyMetadata(false, OnRequireAdminOnFocusChanged));

    public static bool GetRequireAdminOnFocus(DependencyObject element) =>
        (bool)element.GetValue(RequireAdminOnFocusProperty);

    public static void SetRequireAdminOnFocus(DependencyObject element, bool value) =>
        element.SetValue(RequireAdminOnFocusProperty, value);

    public static bool GetBindPassword(DependencyObject element) =>
        (bool)element.GetValue(BindPasswordProperty);

    public static void SetBindPassword(DependencyObject element, bool value) =>
        element.SetValue(BindPasswordProperty, value);

    public static string GetBoundPassword(DependencyObject element) =>
        (string)element.GetValue(BoundPasswordProperty);

    public static void SetBoundPassword(DependencyObject element, string value) =>
        element.SetValue(BoundPasswordProperty, value);

    private static void OnRequireAdminOnFocusChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox)
            return;

        if (e.OldValue is true)
            passwordBox.PreviewMouseLeftButtonDown -= HandleAdminGuardMouseDown;
        if (e.NewValue is true)
            passwordBox.PreviewMouseLeftButtonDown += HandleAdminGuardMouseDown;
    }

    private static void HandleAdminGuardMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (StartupElevation.IsAdministrator() || sender is not PasswordBox passwordBox)
            return;

        e.Handled = true;
        var owner = Window.GetWindow(passwordBox);
        if (owner is null)
            return;

        var dialog = new Views.ChildSessionElevationDialog(owner);
        if (dialog.ShowDialog() == true)
        {
            if (dialog.EnableRunAsAdministrator && owner.DataContext is ViewModels.WorkbenchViewModel vm)
                vm.SetRunAsAdministratorPreference(true);

            if (StartupElevation.TryRestartAsAdministrator(out var error))
            {
                Application.Current.Shutdown();
            }
            else if (error is not null)
            {
                MessageBox.Show(owner, $"管理员重启失败：{error}", "需要管理员权限",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private static void OnBindPasswordChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox)
            return;

        if (e.OldValue is true)
            passwordBox.PasswordChanged -= HandlePasswordChanged;
        if (e.NewValue is true)
            passwordBox.PasswordChanged += HandlePasswordChanged;
    }

    private static void OnBoundPasswordChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox || (bool)passwordBox.GetValue(UpdatingPasswordProperty))
            return;

        passwordBox.PasswordChanged -= HandlePasswordChanged;
        passwordBox.Password = e.NewValue as string ?? string.Empty;
        passwordBox.PasswordChanged += HandlePasswordChanged;
    }

    private static void HandlePasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not PasswordBox passwordBox)
            return;

        passwordBox.SetValue(UpdatingPasswordProperty, true);
        SetBoundPassword(passwordBox, passwordBox.Password);
        passwordBox.SetValue(UpdatingPasswordProperty, false);
    }
}
