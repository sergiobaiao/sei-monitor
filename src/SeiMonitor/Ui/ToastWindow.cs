using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SeiMonitor.Core;

namespace SeiMonitor.Ui;

/// <summary>
/// Notificação persistente no canto inferior direito: fica na tela até o usuário fechar ou abrir o processo.
/// </summary>
public sealed class ToastWindow : Window
{
    private const double ToastWidth = 340;
    private const double Gap = 8;
    private static readonly List<ToastWindow> Open = new();

    private ToastWindow(MonitoredProcess process, string headline, Action<MonitoredProcess> openProcess)
    {
        Width = ToastWidth;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Title = $"SEI Monitor — {process.ProtocoloFormatado}";
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = SystemParameters.WorkArea.Right - ToastWidth - Gap;
        Top = SystemParameters.WorkArea.Bottom;

        var title = Text(headline, 11, FontWeights.SemiBold, "FgMuted");
        var close = new Button { Content = "✕", Padding = new Thickness(6, 0, 6, 0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "Fechar" };
        close.SetResourceReference(ForegroundProperty, "FgMuted");
        close.Click += (_, _) => Close();

        var header = new DockPanel();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(title);

        var open = new Button { Content = "Abrir processo", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 8, 0, 0), BorderThickness = new Thickness(0), Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Right, Cursor = System.Windows.Input.Cursors.Hand };
        open.SetResourceReference(BackgroundProperty, "AccentBrush");
        open.Click += (_, _) =>
        {
            Close();
            openProcess(process);
        };

        var body = new StackPanel();
        body.Children.Add(header);
        body.Children.Add(Text(process.ProtocoloFormatado, 14, FontWeights.Bold, "Fg"));
        body.Children.Add(Text(process.TipoProcessoExibido, 11, FontWeights.Normal, "FgMuted"));
        if (!string.IsNullOrWhiteSpace(process.UltimaAtividadeExibida))
            body.Children.Add(Text(process.UltimaAtividadeExibida, 12, FontWeights.Normal, "Fg", new Thickness(0, 6, 0, 0)));
        body.Children.Add(open);

        var card = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 12), BorderThickness = new Thickness(1), Child = body };
        card.SetResourceReference(Border.BackgroundProperty, "Bg1");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Content = card;

        Loaded += (_, _) => Restack();
        Closed += (_, _) =>
        {
            Open.Remove(this);
            Restack();
        };
    }

    public static void Notify(MonitoredProcess process, string headline, Action<MonitoredProcess> openProcess)
    {
        var toast = new ToastWindow(process, headline, openProcess);
        Open.Add(toast);
        toast.Show();
    }

    // ponytail: empilha de baixo para cima sem limite; toasts que passarem do topo ficam fora da tela até fechar os de baixo.
    private static void Restack()
    {
        var area = SystemParameters.WorkArea;
        double bottom = area.Bottom - Gap;
        foreach (var toast in Open)
        {
            toast.Left = area.Right - ToastWidth - Gap;
            toast.Top = bottom - toast.ActualHeight;
            bottom = toast.Top - Gap;
        }
    }

    private static TextBlock Text(string text, double size, FontWeight weight, string brushKey, Thickness? margin = null)
    {
        var block = new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0, 2, 0, 0) };
        block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return block;
    }
}
