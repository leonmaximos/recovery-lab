using System.Windows;
using Microsoft.Win32;

namespace RecoveryLab;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();
    private bool _closeAfterOperation;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.SelectedRecord))
                RecordInspectorScroll.ScrollToTop();
            if (args.PropertyName == nameof(MainViewModel.VolumeDetails))
                VolumeInspectorScroll.ScrollToTop();
            if (args.PropertyName == nameof(MainViewModel.IsBusy) && _closeAfterOperation && !_viewModel.IsBusy)
                Dispatcher.BeginInvoke(new Action(Close));
        };
        Loaded += LoadVolumesAsync;
    }

    private void SelectFolder(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        _viewModel.SelectFolder(e.NewValue as FolderNode);

    private async void ChooseRecoveryDestination(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanRecover)
            return;

        var picker = new OpenFolderDialog { Title = "Escolha uma pasta em outra partição ou um pendrive" };
        picker.FolderOk += (_, args) =>
        {
            try
            {
                _viewModel.ValidateRecoveryDestination(picker.FolderName);
            }
            catch (Exception ex) when (MftAnalysisService.IsStorageError(ex) || ex is ArgumentException)
            {
                args.Cancel = true;
                MessageBox.Show(ex.Message, "Destino da recuperação", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        };
        if (picker.ShowDialog(this) == true)
            await _viewModel.RecoverAsync(picker.FolderName);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_viewModel.IsBusy || e.Cancel)
            return;

        e.Cancel = true;
        _closeAfterOperation = true;
        _viewModel.CancelOperation();
    }

    private async void LoadVolumesAsync(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadVolumesAsync;
        await _viewModel.RefreshVolumesAsync();
    }
}
