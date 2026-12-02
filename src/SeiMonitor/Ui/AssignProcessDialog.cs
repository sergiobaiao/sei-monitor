using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using SeiMonitor.Core;

namespace SeiMonitor.Ui;

/// <summary>Popup para escolher o usuário da unidade que recebe o processo.</summary>
public sealed class AssignProcessDialog : Window
{
    private readonly ComboBox _users;

    public SeiUsuarioItem? SelectedUser => _users.SelectedItem as SeiUsuarioItem;

    public AssignProcessDialog(Window owner, string protocolo, IReadOnlyList<SeiUsuarioItem> users)
    {
        Owner = owner;
        Title = "Atribuir processo";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Bg1");
        SetResourceReference(ForegroundProperty, "Fg");

        _users = new ComboBox { ItemsSource = users, DisplayMemberPath = nameof(SeiUsuarioItem.Exibicao), Height = 28, Margin = new Thickness(0, 6, 0, 16) };
        System.Windows.Automation.AutomationProperties.SetName(_users, "Usuário da unidade");

        var confirm = new Button { Content = "Atribuir", IsDefault = true, IsEnabled = false, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
        var cancel = new Button { Content = "Cancelar", IsCancel = true, MinWidth = 90, Padding = new Thickness(10, 4, 10, 4) };
        _users.SelectionChanged += (_, _) => confirm.IsEnabled = _users.SelectedItem != null;
        confirm.Click += (_, _) => DialogResult = true;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = $"Atribuir o processo {protocolo} a:", FontWeight = FontWeights.SemiBold });
        root.Children.Add(_users);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => _users.Focus();
    }
}
