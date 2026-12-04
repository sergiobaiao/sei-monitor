using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SeiMonitor.Core;

namespace SeiMonitor.Ui;

/// <summary>
/// Janela flyout suspensa estilo Windows Widgets ancorada à barra de tarefas.
/// Suporta fechamento automático em Deactivated, contadores e atalhos rápidos de processos.
/// </summary>
public partial class TaskbarFlyoutWindow : Window
{
    private readonly Config _config;
    private readonly ISeiPoller _poller;
    private readonly Database _db;
    private readonly IShellInterop _shell;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly TaskbarFlyoutViewModel _viewModel;

    public DateTime LastDeactivatedTime { get; private set; } = DateTime.MinValue;
    public TaskbarFlyoutViewModel ViewModel => _viewModel;

    public TaskbarFlyoutWindow(
        Config config,
        ISeiPoller poller,
        Database db,
        IShellInterop? shell = null,
        IUiDispatcher? dispatcher = null)
    {
        InitializeComponent();

        _config = config ?? throw new ArgumentNullException(nameof(config));
        _poller = poller ?? throw new ArgumentNullException(nameof(poller));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _shell = shell ?? Win32ShellInterop.Instance;
        _uiDispatcher = dispatcher ?? new WpfDispatcher(Dispatcher);

        _viewModel = new TaskbarFlyoutViewModel(_db, _config, _poller, _uiDispatcher);
        DataContext = _viewModel;

        Deactivated += OnDeactivated;
        _poller.ProcessChanged += OnProcessChanged;
        _poller.SyncCompleted += OnSyncCompleted;

        RefreshData();
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        LastDeactivatedTime = DateTime.UtcNow;
        _viewModel.OnDeactivated();
        Hide();
    }

    private void OnProcessChanged(ProcessChangedEventArgs e)
    {
        _uiDispatcher.BeginInvoke(RefreshData);
    }

    private void OnSyncCompleted(SyncResult result)
    {
        _uiDispatcher.BeginInvoke(() =>
        {
            RefreshData();
            BtnSync.IsEnabled = true;
        });
    }

    /// <summary>
    /// Exibe e posiciona a janela flyout ancorada à barra de tarefas e adjacente ao widget.
    /// </summary>
    public void ShowAndPosition(TaskbarWidgetWindow widget)
    {
        ArgumentNullException.ThrowIfNull(widget);

        RefreshData();
        _viewModel.IsOpen = true;

        var info = _shell.GetTaskbarInfo();
        var workArea = SystemParameters.WorkArea;
        var dpi = VisualTreeHelper.GetDpi(this);

        double widgetLeft = widget.Left;
        double widgetTop = widget.Top;
        double widgetWidth = widget.Width;
        double widgetHeight = widget.Height;

        var widgetHwnd = new System.Windows.Interop.WindowInteropHelper(widget).Handle;
        if (widgetHwnd != IntPtr.Zero && _shell.GetWindowRect(widgetHwnd, out var wRect) && wRect.Width > 0)
        {
            widgetLeft = wRect.Left / dpi.DpiScaleX;
            widgetTop = wRect.Top / dpi.DpiScaleY;
            widgetWidth = wRect.Width / dpi.DpiScaleX;
            widgetHeight = wRect.Height / dpi.DpiScaleY;
        }

        var (left, top) = Win32Taskbar.CalculateFlyoutPosition(
            info,
            widgetLeft,
            widgetTop,
            widgetWidth,
            widgetHeight,
            Width,
            Height,
            workArea
        );

        Left = left;
        Top = top;

        Show();
        Activate();
    }

    public void RefreshData()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshData);
            return;
        }

        _viewModel.RefreshData();

        TxtGreeting.Text = _viewModel.Greeting;
        TxtSubheader.Text = _viewModel.Subheader;

        CntDestinados.Text = _viewModel.CountDestinados.ToString();
        CntTerceiros.Text = _viewModel.CountTerceiros.ToString();
        CntAcomp.Text = _viewModel.CountAcomp.ToString();
        CntCaixa.Text = _viewModel.CountCaixa.ToString();

        // Box ativo com borda grossa; lista mostra os processos dele.
        foreach (var box in new[] { BoxAtribuidos, BoxGeral, BoxAcomp, BoxCaixa })
            box.BorderThickness = new Thickness(box.Tag as string == _viewModel.ListFilter.ToString() ? 2.5 : 1);

        TxtListTitle.Text = _viewModel.ListTitle;
        BadgeListHeader.Text = $"({_viewModel.Processos.Count})";
        PanelProcessos.Children.Clear();
        if (_viewModel.Processos.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "Nenhum processo.",
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 4)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "FgDim");
            PanelProcessos.Children.Add(empty);
        }
        else
        {
            foreach (var proc in _viewModel.Processos)
            {
                PanelProcessos.Children.Add(CreateProcessRow(proc));
            }
        }

        TxtLastSync.Text = _viewModel.LastSyncText;
    }

    private UIElement CreateProcessRow(MonitoredProcess proc)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6)
        };
        border.SetResourceReference(Border.BackgroundProperty, "Bg3");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textStack = new StackPanel { ToolTip = proc.DescricaoExibida };

        // Número: não lido em negrito vermelho, lido normal (mesma regra da janela principal).
        var txtProtocolo = new TextBlock
        {
            Text = proc.ProtocoloFormatado,
            FontWeight = proc.IsReadLocally ? FontWeights.Normal : FontWeights.Bold,
            FontSize = 11
        };
        txtProtocolo.SetResourceReference(TextBlock.ForegroundProperty, proc.IsReadLocally ? "Fg" : "UrgentBrush");
        textStack.Children.Add(txtProtocolo);

        var descricao = new TextBlock
        {
            Text = proc.DescricaoExibida,
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        };
        descricao.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        textStack.Children.Add(descricao);

        grid.Children.Add(textStack);
        Grid.SetColumn(textStack, 0);

        // Botão de ação rápida: Abrir no SEI web
        var btnOpen = new Button
        {
            Content = "🌐",
            ToolTip = "Abrir processo no SEI",
            FontSize = 11,
            Width = 24,
            Height = 24,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center
        };
        btnOpen.SetResourceReference(Button.ForegroundProperty, "FgMuted");
        btnOpen.Click += (_, _) => OpenProcessInBrowser(proc);

        grid.Children.Add(btnOpen);
        Grid.SetColumn(btnOpen, 1);

        border.Child = grid;
        return border;
    }

    private void OpenProcessInBrowser(MonitoredProcess proc)
    {
        try
        {
            string baseUrl = _config.SeiWsseiBaseUrl.Replace("/api/v2", "/sei");
            string url = $"{baseUrl}/controlador.php?acao=procedimento_trabalhar&id_procedimento={proc.Id}";

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            _db.SetLocalReadStatus(proc.Id, isRead: true, docCount: proc.TotalDocumentos);
            RefreshData();
        }
        catch (Exception ex)
        {
            _db.Log("WARN", $"Falha ao abrir processo no navegador: {ex.Message}");
        }
    }

    private void OnBoxClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<ProcessListFilter>(tag, out var filter))
        {
            _viewModel.ToggleFilter(filter);
            RefreshData();
        }
        e.Handled = true;
    }

    private async void OnSyncClick(object sender, RoutedEventArgs e)
    {
        BtnSync.IsEnabled = false;
        try
        {
            await _poller.SyncNowAsync();
        }
        finally
        {
            BtnSync.IsEnabled = true;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        _viewModel.OnDeactivated();
        Hide();
    }

    private void OnOpenMainPanelClick(object sender, RoutedEventArgs e)
    {
        _viewModel.OnDeactivated();
        Hide();
        // Application.MainWindow é a primeira janela criada (a Fence), não o painel de controle.
        (Application.Current as App)?.RestoreAndFocusMainWindow();
    }

    protected override void OnClosed(EventArgs e)
    {
        _poller.ProcessChanged -= OnProcessChanged;
        _poller.SyncCompleted -= OnSyncCompleted;
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
