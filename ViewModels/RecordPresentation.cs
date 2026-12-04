using System.Globalization;
using System.IO;

namespace RecoveryLab;

internal sealed record DetailField(string Label, string Value);
internal sealed record DetailSection(string Title, IReadOnlyList<DetailField> Fields);

internal sealed class RecordRow(MftEntry entry)
{
    internal MftEntry Entry { get; } = entry;
    public long Number => Entry.Number;
    public bool CanRecover => Entry.Recovery.IsEligible;
    public string Name => Entry.DisplayName;
    public string Status => Entry.Recovery.State switch
    {
        RecoveryState.Resident => "Residente",
        RecoveryState.FreeClusters => "Clusters livres",
        RecoveryState.Reallocated => "Clusters ocupados",
        _ => "Indisponível"
    };
    public ulong? Size => Entry.Recovery.Size is long size ? (ulong)size
        : Entry.MainStream?.DataSize ?? Entry.PrimaryName?.RealSize;
    public string SizeText => FormatBytes(Size);
    public DateTime? DeletionDate => Entry.DeletedAtUtc ?? Entry.Origin.RecycledAtUtc;
    public string DeletionDateText => DeletionDate?.ToLocalTime().ToString("dd/MM/yyyy HH:mm", Portuguese) ?? "Desconhecida";
    public string DeletionDateSource => Entry.DeletedAtUtc.HasValue ? "Exclusão no volume"
        : Entry.Origin.RecycledAtUtc.HasValue ? (Entry.OriginalPath is null ? "Pasta na Lixeira" : "Envio à Lixeira") : "";
    private NtfsTimes? Times => Entry.StandardInformation?.Times ?? Entry.PrimaryName?.Times;
    public string FolderDisplay => Entry.Origin.Kind == OriginKind.Partial
        ? $@"…\{Entry.Origin.Directory}"
        : Entry.Origin.Directory ?? Entry.Origin.Label;

    internal bool MatchesExtension(ReadOnlySpan<char> extension) => extension.IsEmpty ||
        (!Entry.IsRecycleMetadata && Path.GetExtension(Name.AsSpan()).TrimStart('.')
            .Equals(extension, StringComparison.OrdinalIgnoreCase));

    internal bool MatchesSearch(string search) => search.Length == 0 ||
        ContainsName(Name, search) || ContainsName(FolderDisplay, search) ||
        Entry.Names.Any(name => ContainsName(name.Name, search));

    private static bool ContainsName(string name, string search) => Portuguese.CompareInfo.IndexOf(name, search,
        CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    internal IReadOnlyList<DetailSection> GetDetails()
    {
        var header = Entry.Header;
        var name = Entry.PrimaryName;
        var details = new List<DetailSection>
        {
            new("Registro MFT",
            [
                new("Número do registro", FormatNumber(Number)),
                new("Sequência", FormatNumber(header.Sequence)),
                new("Diretório pai", name is null ? "—" : $"#{FormatNumber(name.ParentRecord)} · seq. {name.ParentSequence}"),
                new("Vínculos físicos", FormatNumber(header.HardLinks)),
                new("Flags do registro", $"0x{header.Flags:X4}"),
                new("Tamanho lógico do arquivo", SizeText),
                new("Tamanho alocado do arquivo",
                    FormatBytes(Entry.MainStream?.AllocatedSize ?? name?.AllocatedSize)),
                new("Espaço usado no registro", FormatBytes(header.UsedSize)),
                new("Espaço alocado ao registro", FormatBytes(header.AllocatedSize))
            ])
        };

        details.Insert(0, new("Recuperação", [new(Status, Entry.Recovery.Detail)]));
        var originInfo = new List<DetailField> { new(Entry.Origin.Label, Entry.OriginalPath ?? FolderDisplay) };
        if (Entry.JournalName is not null && Entry.Origin.Kind != OriginKind.Journal)
            originInfo.Add(new("Nome anterior", "Identificado pelo diário USN."));
        if (Entry.IsRecycleMetadata)
            originInfo.Add(new("Tipo de entrada", "Metadados internos da Lixeira"));
        details.Insert(0, new("Pasta de origem", originInfo));

        if (Entry.Warnings.Count > 0)
            details.Insert(0, new("Metadados incompletos",
                Entry.Warnings.Select(warning => new DetailField("Falha de interpretação", warning)).ToArray()));

        details.Add(new("Exclusão e Lixeira",
        [
            new("Exclusão do arquivo no volume (USN)",
                FormatTime(Entry.DeletedAtUtc?.ToLocalTime(), "Desconhecida")),
            new(Entry.OriginalPath is null && Entry.Origin.RecycledAtUtc.HasValue
                    ? "Envio da pasta à Lixeira ($I)" : "Envio do arquivo à Lixeira ($I)",
                FormatTime(Entry.Origin.RecycledAtUtc?.ToLocalTime(), "Desconhecida"))
        ]));

        if (Times is NtfsTimes times)
        {
            uint flags = Entry.StandardInformation?.Flags ?? name?.Flags ?? 0;
            details.Add(new("Datas e atributos do arquivo",
            [
                new("Origem", Entry.StandardInformation is null ? "$FILE_NAME" : "$STANDARD_INFORMATION"),
                new("Criação (UTC)", FormatTime(times.Created)),
                new("Modificação (UTC)", FormatTime(times.Modified)),
                new("Alteração na MFT (UTC)", FormatTime(times.MftModified)),
                new("Último acesso (UTC)", FormatTime(times.Accessed)),
                new("Flags do arquivo", $"0x{flags:X8}")
            ]));
        }

        if (Entry.Names.Count > 0)
        {
            details.Add(new("Nomes no NTFS", Entry.Names.Select(item => new DetailField(item.Namespace,
                $"{item.Name} · pai #{item.ParentRecord} · seq. {item.ParentSequence}")).ToArray()));
        }

        foreach (var stream in Entry.Streams)
        {
            var fields = new List<DetailField>
            {
                new("Residência", Residency(stream.IsResident)),
                new("ID e flags", $"#{stream.Id} · 0x{stream.Flags:X4}"),
                new("Tamanho lógico", FormatBytes(stream.DataSize))
            };

            if (!stream.IsResident)
            {
                fields.AddRange(
                [
                    new("Tamanho alocado", FormatBytes(stream.AllocatedSize)),
                    new("Tamanho inicializado", FormatBytes(stream.InitializedSize)),
                    new("Tamanho comprimido/alocado", FormatBytes(stream.CompressedSize)),
                    new("Intervalo de VCN", $"{stream.StartVcn}–{stream.EndVcn}"),
                    new("Unidade de compressão", $"{stream.CompressionUnit}"),
                    new("Data runs", FormatNumber(stream.Runs.Count))
                ]);

                fields.AddRange(stream.Runs.Select((run, index) => new DetailField(
                    $"Trecho {index + 1} · {FormatNumber(run.ClusterCount)} clusters",
                    $"VCN {FormatNumber(run.StartVcn)} · " +
                    (run.StartLcn is long lcn ? $"LCN {FormatNumber(lcn)}" : "esparso"))));
            }

            details.Add(new($"$DATA · {stream.Name ?? "sem nome"}", fields));
        }

        if (Entry.Attributes.Count > 0)
        {
            details.Add(new("Atributos NTFS", Entry.Attributes.Select(attribute => new DetailField(
                $"{attribute.TypeName}{(attribute.Name is not null ? $" · {attribute.Name}" : "")}",
                $"ID {attribute.Id} · 0x{attribute.TypeId:X} · {Residency(attribute.IsResident)} · " +
                $"{FormatBytes(attribute.Length)} · flags 0x{attribute.Flags:X4}")).ToArray()));
        }

        return details;
    }

    internal static IReadOnlyList<DetailSection> GetVolumeDetails(ScanResult result)
    {
        var volume = result.Volume;
        List<DetailSection> details =
        [
            new("Setor de inicialização",
            [
                new("Sistema de arquivos", volume.OemId),
                new("Assinatura", $"0x{volume.BootSignature:X4}"),
                new("Total de setores", FormatNumber(volume.TotalSectors)),
                new("Bytes por setor", FormatNumber(volume.BytesPerSector)),
                new("Setores por cluster", FormatNumber(volume.SectorsPerCluster)),
                new("Tamanho do cluster", FormatBytes((ulong)volume.ClusterSize))
            ]),
            new("Tabela Mestra de Arquivos",
            [
                new("Cluster inicial da MFT", FormatNumber(volume.MftStartCluster)),
                new("Cluster do espelho da MFT", FormatNumber(volume.MftMirrorCluster)),
                new("Deslocamento inicial", FormatBytes((ulong)volume.MftOffset)),
                new("Tamanho de um registro", FormatBytes((ulong)volume.RecordSize)),
                new("Tamanho lógico da MFT", FormatBytes((ulong)result.MftSize)),
                new("Registros examinados", FormatNumber(result.Examined))
            ]),
            new("Ocorrências",
            [
                new("Slots sem assinatura FILE", FormatNumber(result.InvalidSignatures)),
                new("Falhas na validação USA", FormatNumber(result.FixupFailures)),
                new("Registros com atributos inválidos", FormatNumber(result.AttributeFailures))
            ])
        ];

        if (result.JournalInfo is string journal)
            details.Add(new("Diário USN", [new("Nomes e datas de exclusão", journal)]));

        if (result.BitmapWarning is string warning)
            details.Add(new("Mapa de alocação", [new("$Bitmap", warning)]));

        if (result.FixupExamples.Count > 0)
            details.Add(new("Exemplos de falhas USA", result.FixupExamples
                .Select(error => new DetailField("Falha de validação", error)).ToArray()));

        return details;
    }

    private static readonly CultureInfo Portuguese = CultureInfo.GetCultureInfo("pt-BR");

    private static string Residency(bool resident) => resident ? "Residente" : "Não residente";
    private static string FormatTime(DateTime? value, string missing = "—") =>
        value?.ToString("dd/MM/yyyy HH:mm:ss", Portuguese) ?? missing;
    private static string FormatBytes(ulong? bytes) => bytes is ulong size ? $"{FormatNumber(size)} B" : "—";
    internal static string FormatNumber<T>(T number) where T : IFormattable => number.ToString("N0", Portuguese);
}
