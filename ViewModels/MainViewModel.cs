using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;

namespace RecoveryLab;

internal enum RecordFilter { All, Eligible, Unavailable }
internal enum AnalysisState { Ready, Reading, Recovering, Complete, Recovered, Warnings, Cancelled, Failed }
internal sealed record FilterOption(string Label, RecordFilter Filter);
internal sealed record ScopeOption(string Label, bool PersonalOnly);
internal sealed record Metric(string Label, string Value, string Glyph, string Description);

internal sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly RelayCommand _analyze;
    private readonly RelayCommand _refresh;
    private readonly RelayCommand _cancel;
    private CancellationTokenSource? _operation;
    private VolumeOption? _selectedVolume;
    private RecordRow? _selectedRecord;
    private ListCollectionView _records = new(Array.Empty<RecordRow>());
    private string _search = "";
    private FilterOption _selectedFilter;
    private ScopeOption _selectedScope;
    private string _extensionFilter = "";
    private FolderBrowser? _browser;
    private FolderNode? _selectedFolder;
    private ScanResult? _result;
    private bool _isRefreshing;
    private bool _fatalError;
    private int _eligibleCount;
    private ScanProgress _progress = new(0, 0);
    private AnalysisState _state = AnalysisState.Ready;
    private string _statusDetail = "Aguardando a detecção dos volumes NTFS.";
    private string _volumeHint = "";

    internal MainViewModel()
    {
        _selectedFilter = Filters[0];
        _selectedScope = Scopes[0];
        _analyze = new RelayCommand(async () => await AnalyzeAsync(), () => SelectedVolume is not null && CanChooseVolume);
        _refresh = new RelayCommand(async () => await RefreshVolumesAsync(), () => CanChooseVolume);
        _cancel = new RelayCommand(CancelOperation, () => _operation is { IsCancellationRequested: false });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<VolumeOption> Volumes { get; } = [];
    public IReadOnlyList<FilterOption> Filters { get; } =
    [
        new("Todos os status", RecordFilter.All),
        new("Elegíveis", RecordFilter.Eligible),
        new("Indisponíveis", RecordFilter.Unavailable)
    ];

    public IReadOnlyList<ScopeOption> Scopes { get; } =
    [
        new("Todo o volume", false),
        new("Pastas pessoais", true)
    ];

    public ICommand AnalyzeCommand => _analyze;
    public ICommand RefreshVolumesCommand => _refresh;
    public ICommand CancelCommand => _cancel;

    public VolumeOption? SelectedVolume
    {
        get => _selectedVolume;
        set
        {
            if (!Set(ref _selectedVolume, value))
                return;

            _fatalError = false;
            SetResult(null);
            SetStatus(AnalysisState.Ready, value is null
                ? "Selecione um volume NTFS disponível."
                : "Clique em Iniciar análise para examinar a MFT.");
            _analyze.Invalidate();
            Notify(nameof(CanRecover));
        }
    }

    public RecordRow? SelectedRecord
    {
        get => _selectedRecord;
        set
        {
            if (Set(ref _selectedRecord, value))
                Notify(nameof(HasSelection), nameof(RecordDetails), nameof(CanRecover));
        }
    }

    public string Search
    {
        get => _search;
        set
        {
            if (Set(ref _search, value))
                RefreshRecords();
        }
    }

    public FilterOption SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (value is not null && Set(ref _selectedFilter, value))
                RefreshRecords();
        }
    }

    public ScopeOption SelectedScope
    {
        get => _selectedScope;
        set
        {
            if (value is not null && Set(ref _selectedScope, value))
            {
                _selectedFolder = null;
                Notify(nameof(FolderRoots), nameof(FolderHeading), nameof(HasFolders));
                RefreshRecords();
            }
        }
    }

    public string ExtensionFilter
    {
        get => _extensionFilter;
        set
        {
            if (Set(ref _extensionFilter, value))
                RefreshRecords();
        }
    }

    private FolderTree? ActiveTree => SelectedScope.PersonalOnly ? _browser?.Personal : _browser?.All;
    public IReadOnlyList<FolderNode> FolderRoots => ActiveTree is { Root.Count: > 0 } tree ? [tree.Root] : [];
    public bool HasFolders => ActiveTree is { Root.Count: > 0 };
    public string FolderHeading => _selectedFolder?.Breadcrumb ?? SelectedScope.Label;
    public string FolderEmptyMessage => HasResult ? "Nenhuma pasta nesta visualização."
        : "As pastas aparecem após a análise.";
    public ListCollectionView Records => _records;
    public bool HasSelection => SelectedRecord is not null;
    public bool HasResult => _result is not null;
    public bool HasRows => Records.Count > 0;
    public string ResultCount => _result is null ? "" :
        $"{RecordRow.FormatNumber(Records.Count)} de {RecordRow.FormatNumber(_selectedFolder?.Count ?? ActiveTree?.Root.Count ?? 0)}";
    public string EmptyMessage => IsBusy && !HasResult ? "Analisando os registros da MFT…" : _result switch
    {
        null => "Os candidatos aparecerão após a análise.",
        { Records.Count: 0 } => "A MFT não contém registros excluídos identificáveis.",
        _ when ActiveTree?.Root.Count == 0 => "Nenhum candidato foi associado às pastas pessoais.",
        _ => "Nenhum arquivo corresponde aos filtros nesta pasta."
    };
    public IReadOnlyList<DetailSection> RecordDetails => SelectedRecord?.GetDetails() ?? [];
    public IReadOnlyList<DetailSection> VolumeDetails => _result is null ? [] : RecordRow.GetVolumeDetails(_result);

    public bool IsBusy => _operation is not null;
    public bool CanChooseVolume => !IsBusy && !_isRefreshing;
    public bool CanRecover => CanChooseVolume && _result is not null && SelectedVolume is not null
        && SelectedRecord?.CanRecover == true;
    public bool IsIndeterminate => _progress.Total == 0;
    public long ProgressMaximum => Math.Max(1, _progress.Total);
    public long ProgressValue => _progress.Examined;
    public AnalysisState State => _state;
    public string StatusDetail => _statusDetail;
    public string VolumeHint => _volumeHint;

    public string StatusTitle => State switch
    {
        AnalysisState.Reading => "Análise em andamento",
        AnalysisState.Recovering => "Recuperação em andamento",
        AnalysisState.Recovered => "Arquivo gravado",
        AnalysisState.Complete => "Análise concluída",
        AnalysisState.Warnings => "Análise concluída com ocorrências",
        AnalysisState.Cancelled => "Operação cancelada",
        AnalysisState.Failed => "Falha na operação",
        _ => SelectedVolume is null ? "Seleção de volume" : "Pronto para analisar"
    };

    public IReadOnlyList<Metric> Metrics =>
    [
        new("Examinados", Count(_result?.Examined), "\uE9D9", "Registros examinados na MFT do volume."),
        new("Registros válidos", Count(_result?.ValidRecords), "\uE73E", "Registros FILE aprovados na validação USA."),
        new("Candidatos", Count(_result?.Records.Count), "\uE8A5", "Registros-base de arquivos sem a marca de uso."),
        new("Elegíveis", Count(HasResult ? _eligibleCount : null), "\uE898", "Conteúdo residente ou clusters livres na consulta."),
        new("Ocorrências", Count(_result?.Errors ?? (_fatalError ? 1 : null)), "\uE7BA", "Falhas de leitura ou validação.")
    ];

    private async Task AnalyzeAsync()
    {
        if (SelectedVolume is not VolumeOption volume || !CanChooseVolume)
            return;

        _fatalError = false;
        SetResult(null);
        using var operation = StartOperation(AnalysisState.Reading, "Carregando os extents da MFT e o mapa de alocação…");
        var progress = TrackProgress(operation, AnalysisState.Reading, "Registros examinados");
        try
        {
            var (result, browser) = await Task.Run(() =>
            {
                operation.Token.ThrowIfCancellationRequested();
                using var source = volume.Open();
                var scan = MftAnalysisService.Analyze(source.ReadBytes, source.VolumeId, volume.Letter,
                    progress, operation.Token, token => NtfsJournal.Read(source.VolumeId, token));
                return (scan, FolderBrowser.Create(scan, operation.Token));
            });

            SetResult(result, browser);
            SelectedRecord = Records.OfType<RecordRow>().FirstOrDefault();
            SetStatus(result.Errors == 0 ? AnalysisState.Complete : AnalysisState.Warnings,
                result.Errors == 0 ? "A MFT do volume foi examinada."
                    : "Consulte as ocorrências na aba Volume e os detalhes dos registros.");
        }
        catch (OperationCanceledException)
        {
            SetStatus(AnalysisState.Cancelled, "A análise foi interrompida.");
        }
        catch (Exception ex) when (MftAnalysisService.IsStorageError(ex))
        {
            _fatalError = true;
            Notify(nameof(Metrics));
            SetStatus(AnalysisState.Failed, ErrorMessage(ex));
        }
        finally
        {
            EndOperation();
        }
    }

    internal void ValidateRecoveryDestination(string destination)
    {
        if (_result is ScanResult result)
            RecoveryService.ValidateDestination(destination, result.VolumeId);
    }

    internal async Task RecoverAsync(string destination)
    {
        if (!CanRecover || SelectedVolume is not VolumeOption volume || _result is not ScanResult result ||
            SelectedRecord is not RecordRow selected)
            return;

        using var operation = StartOperation(AnalysisState.Recovering, $"Validando o registro de {selected.Name}…");
        var progress = TrackProgress(operation, AnalysisState.Recovering, "Bytes copiados");
        try
        {
            string path = await Task.Run(() =>
                RecoveryService.Recover(volume, result, selected.Entry, destination, progress, operation.Token));
            SetStatus(AnalysisState.Recovered, path);
        }
        catch (OperationCanceledException)
        {
            SetStatus(AnalysisState.Cancelled, "A recuperação foi interrompida.");
        }
        catch (Exception ex) when (MftAnalysisService.IsStorageError(ex) || ex is ArgumentException)
        {
            SetStatus(AnalysisState.Failed, ErrorMessage(ex));
        }
        finally
        {
            EndOperation();
        }
    }

    internal void CancelOperation()
    {
        _operation?.Cancel();
        _cancel.Invalidate();
    }

    internal async Task RefreshVolumesAsync()
    {
        if (!CanChooseVolume)
            return;

        _isRefreshing = true;
        NotifyOperation();
        Set(ref _volumeHint, "Procurando volumes NTFS…", nameof(VolumeHint));
        if (SelectedVolume is null)
            SetStatus(AnalysisState.Ready, VolumeHint);

        try
        {
            char? previousLetter = SelectedVolume?.Letter;
            var detected = await Task.Run(VolumeCatalog.GetNtfsVolumes);
            foreach (var volume in Volumes.Where(volume => !detected.Contains(volume)).ToArray())
                Volumes.Remove(volume);
            foreach (var volume in detected.Where(volume => !Volumes.Contains(volume)))
                Volumes.Add(volume);

            SelectedVolume = Volumes.FirstOrDefault(volume => volume.Letter == previousLetter) ?? Volumes.FirstOrDefault();
            Set(ref _volumeHint, detected.Count == 0 ? "Nenhum volume NTFS disponível foi detectado."
                : "A análise percorre a MFT do volume selecionado.", nameof(VolumeHint));
            if (SelectedVolume is null)
                SetStatus(AnalysisState.Ready, VolumeHint);
        }
        catch (Exception ex) when (MftAnalysisService.IsStorageError(ex))
        {
            Set(ref _volumeHint, $"Falha ao listar os volumes. {ex.Message}", nameof(VolumeHint));
            if (SelectedVolume is null)
                SetStatus(AnalysisState.Ready, VolumeHint);
        }
        finally
        {
            _isRefreshing = false;
            NotifyOperation();
        }
    }

    private CancellationTokenSource StartOperation(AnalysisState state, string detail)
    {
        _operation = new CancellationTokenSource();
        _progress = new ScanProgress(0, 0);
        SetStatus(state, detail);
        NotifyOperation();
        return _operation;
    }

    private IProgress<ScanProgress> TrackProgress(CancellationTokenSource operation, AnalysisState state, string label) =>
        new Progress<ScanProgress>(update =>
        {
            if (_operation != operation || State != state)
                return;

            _progress = update;
            SetStatus(state, update.Detail ??
                $"{label} · {RecordRow.FormatNumber(update.Examined)} de {RecordRow.FormatNumber(update.Total)}");
            Notify(nameof(IsIndeterminate), nameof(ProgressMaximum), nameof(ProgressValue));
        });

    private void EndOperation()
    {
        _operation = null;
        NotifyOperation();
    }

    private void SetResult(ScanResult? result, FolderBrowser? browser = null)
    {
        SelectedRecord = null;
        _result = result;
        _browser = browser;
        _selectedFolder = null;
        var rows = browser?.Rows ?? [];
        _eligibleCount = rows.Count(row => row.CanRecover);
        _records = new ListCollectionView(rows) { Filter = Matches };
        Notify(nameof(FolderRoots), nameof(FolderHeading), nameof(FolderEmptyMessage), nameof(HasFolders),
            nameof(Records), nameof(HasResult),
            nameof(HasRows), nameof(EmptyMessage), nameof(Metrics), nameof(ResultCount),
            nameof(VolumeDetails), nameof(CanRecover));
    }

    internal void SelectFolder(FolderNode? folder)
    {
        var tree = ActiveTree;
        if (folder is not null && (tree is null || !folder.IsWithin(tree.Root)))
            return;

        if (Set(ref _selectedFolder, folder, nameof(FolderHeading)))
            RefreshRecords();
    }

    private bool Matches(object item) => item is RecordRow row &&
        ActiveTree?.Includes(row, _selectedFolder) == true &&
        row.MatchesExtension(ExtensionFilter.AsSpan().Trim().TrimStart('.')) &&
        row.MatchesSearch(Search.Trim()) && SelectedFilter.Filter switch
        {
            RecordFilter.Eligible => row.CanRecover,
            RecordFilter.Unavailable => !row.CanRecover,
            _ => true
        };

    private void RefreshRecords()
    {
        Records.Refresh();
        if (SelectedRecord is not null && !Records.Contains(SelectedRecord))
            SelectedRecord = null;

        Notify(nameof(HasRows), nameof(ResultCount), nameof(EmptyMessage));
    }

    private void SetStatus(AnalysisState state, string detail)
    {
        _state = state;
        _statusDetail = detail;
        Notify(nameof(State), nameof(StatusTitle), nameof(StatusDetail));
    }

    private void NotifyOperation()
    {
        Notify(nameof(IsBusy), nameof(CanChooseVolume), nameof(CanRecover), nameof(EmptyMessage),
            nameof(IsIndeterminate), nameof(ProgressMaximum), nameof(ProgressValue));
        _analyze.Invalidate();
        _refresh.Invalidate();
        _cancel.Invalidate();
    }

    private static string Count(long? value) => value is long count ? RecordRow.FormatNumber(count) : "—";

    private static string ErrorMessage(Exception exception) => exception switch
    {
        UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 or 1314 } =>
            "Acesso negado. Verifique as permissões de leitura do volume e de gravação da pasta escolhida.",
        EndOfStreamException => "O volume retornou menos dados do que o esperado. Verifique se ele continua disponível.",
        OverflowException => "A geometria do volume excede os limites aceitos pela análise.",
        _ => exception.Message
    };

    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        Notify(name);
        return true;
    }

    private void Notify(params string[] names)
    {
        foreach (string name in names)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

internal sealed class RelayCommand(Action execute, Func<bool> canExecute) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute();
    public void Execute(object? parameter) => execute();
    internal void Invalidate() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
