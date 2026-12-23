namespace EveCommandCenter.Models;

public sealed class OperationsLedgerRow
{
    public string GroupKey { get; init; } = "";
    public string Group { get; init; } = "";
    public string GroupKind { get; init; } = "";
    public string Characters { get; init; } = "";
    public IReadOnlyList<string> ActiveCharacters { get; init; } = Array.Empty<string>();
    public double MinedUnits { get; init; }
    public double MinedVolumeM3 { get; init; }
    public double UnpricedUnits { get; init; }
    public double UnpricedVolumeM3 { get; init; }
    public IReadOnlyList<string> UnpricedOres { get; init; } = Array.Empty<string>();
    public IReadOnlyList<long> UnresolvedCharacterIds { get; init; } = Array.Empty<long>();
    public bool RequiresReview => UnpricedUnits > 0 || UnresolvedCharacterIds.Count > 0 ||
        (MinedUnits > 0 && (BuybackContracts == 0 || GroupKind == "UNASSIGNED")) ||
        (MinedUnits <= 0 && BuybackContracts > 0);
    public string EvidenceText
    {
        get
        {
            var flags = new List<string>();
            if (UnresolvedCharacterIds.Count > 0) flags.Add("Unresolved ID");
            if (UnpricedUnits > 0) flags.Add("Unpriced ore");
            if (MinedUnits > 0 && BuybackContracts == 0) flags.Add("Mining only");
            if (MinedUnits <= 0 && BuybackContracts > 0) flags.Add("Buyback only");
            if (MinedUnits > 0 && GroupKind == "UNASSIGNED") flags.Add("Ungrouped");
            return flags.Count == 0 ? "Both recorded" : string.Join(" · ", flags);
        }
    }
    public string EvidenceColor => RequiresReview ? "#FFD166" : "#74D6C9";
    public string EvidenceDetail => EvidenceText + (UnresolvedCharacterIds.Count > 0 ? " | Character IDs: " + string.Join(", ", UnresolvedCharacterIds) : "") +
        (UnpricedOres.Count > 0 ? " | Missing prices: " + string.Join(", ", UnpricedOres) : "");
    public string MinedVolumeText => MinedVolumeM3 > 0 ? $"{MinedVolumeM3:N0}" : "-";
    public decimal MinedBuybackValue { get; init; }
    public decimal ContractedBackValue { get; init; }
    public int BuybackContracts { get; init; }
    public DateTimeOffset? LastBuyback { get; init; }

    public bool HasMiningData =>
        MinedBuybackValue > 0 && UnpricedUnits == 0;

    public decimal DifferenceValue =>
        MinedBuybackValue -
        ContractedBackValue;

    public decimal? CoveragePercent =>
        HasMiningData
            ? ContractedBackValue /
              MinedBuybackValue *
              100m
            : null;

    public string MinedText =>
        UnpricedUnits > 0 ? (MinedBuybackValue > 0 ? FormatIsk(MinedBuybackValue) + " (partial)" : "N/A") :
        MinedUnits <= 0 ? "N/A" : FormatIsk(MinedBuybackValue);

    public string ContractedBackText =>
        FormatIsk(ContractedBackValue);

    public string DifferenceText =>
        !HasMiningData
            ? "N/A"
            : DifferenceValue >= 0
                ? FormatIsk(DifferenceValue)
                : "OVER " +
                  FormatIsk(-DifferenceValue);

    public string CoverageText =>
        CoveragePercent.HasValue
            ? CoveragePercent.Value.ToString("N1") + "%"
            : "N/A";

    public string LastBuybackText =>
        LastBuyback?
            .ToLocalTime()
            .ToString("dd MMM HH:mm") ??
        "-";

    public string DifferenceColor =>
        !HasMiningData
            ? "#6F9497"
            : DifferenceValue >
              Math.Max(
                  10_000_000m,
                  MinedBuybackValue * 0.05m)
                ? "#FFD166"
                : DifferenceValue <
                  -Math.Max(
                      10_000_000m,
                      MinedBuybackValue * 0.05m)
                    ? "#80BFFF"
                    : "#74D6C9";

    public static string FormatIsk(decimal value)
    {
        decimal absolute =
            Math.Abs(value);

        string text =
            absolute >= 1_000_000_000_000m
                ? (absolute / 1_000_000_000_000m).ToString("0.##") + "t"
                : absolute >= 1_000_000_000m
                    ? (absolute / 1_000_000_000m).ToString("0.##") + "b"
                    : absolute >= 1_000_000m
                        ? (absolute / 1_000_000m).ToString("0.##") + "m"
                        : absolute >= 1_000m
                            ? (absolute / 1_000m).ToString("0.##") + "k"
                            : absolute.ToString("N0");

        return (value < 0 ? "-" : "") +
               text +
               " ISK";
    }
}

public sealed class OperationsLedgerSummary
{
    public IReadOnlyList<OperationsLedgerRow> Rows { get; init; } =
        Array.Empty<OperationsLedgerRow>();

    public decimal MinedBuybackValue =>
        Rows.Sum(
            row =>
                row.MinedBuybackValue);

    public decimal ContractedBackValue =>
        Rows.Sum(
            row =>
                row.ContractedBackValue);

    public decimal UncontractedValue =>
        Rows
            .Where(row => row.HasMiningData)
            .Sum(row =>
                Math.Max(
                    0m,
                    row.DifferenceValue));

    public decimal OverRecordedValue =>
        Rows
            .Where(row => row.HasMiningData)
            .Sum(row =>
                Math.Max(
                    0m,
                    -row.DifferenceValue));

    public int ReviewGroupCount => Rows.Count(r => r.RequiresReview);
    public int MiningOnlyGroups => Rows.Count(r => r.MinedUnits > 0 && r.BuybackContracts == 0);
    public int BuybackOnlyGroups => Rows.Count(r => r.MinedUnits <= 0 && r.BuybackContracts > 0);
    public int UngroupedMiningGroups => Rows.Count(r => r.MinedUnits > 0 && r.GroupKind == "UNASSIGNED");
    public IReadOnlyList<long> UnresolvedCharacterIds => Rows.SelectMany(r => r.UnresolvedCharacterIds).Distinct().Order().ToArray();
    public IReadOnlyList<string> MissingPriceOres => Rows.SelectMany(r => r.UnpricedOres).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
    public double UnpricedVolumeM3 => Rows.Sum(r => r.UnpricedVolumeM3);

    public int GroupCount =>
        Rows.Count;

    public int BuybackContracts =>
        Rows.Sum(
            row =>
                row.BuybackContracts);
}

/// <summary>Observed archive and current observer-list evidence; never a proof of historical completeness.</summary>
public sealed class CorporationMiningCoverage
{
    public DateTime? FirstRecordedDay { get; init; }
    public DateTime? LastRecordedDay { get; init; }
    public int RecordedDaysInRange { get; init; }
    public int ObserversInRange { get; init; }
    public int? CurrentObserverCount { get; init; }
    public int CheckedObservers { get; init; }
    public int PendingObservers { get; init; }
    public int FailedObservers { get; init; }
    public int OverdueObservers { get; init; }
    public DateTimeOffset? ObserverListCheckedUtc { get; init; }
    public bool ObserverListStale { get; init; }
    public string? Warning { get; init; }
    public string CurrentText => CurrentObserverCount.HasValue
        ? $"{CheckedObservers:N0}/{CurrentObserverCount.Value:N0} checked · {PendingObservers:N0} not checked · {FailedObservers:N0} retry · {OverdueObservers:N0} overdue"
        : "Current observer coverage unknown";
    public string HistoryText => FirstRecordedDay.HasValue
        ? $"Archive: {FirstRecordedDay:dd MMM yyyy} – {LastRecordedDay:dd MMM yyyy} UTC · {RecordedDaysInRange:N0} recorded mining days / {ObserversInRange:N0} observers in selected period"
        : "No recorded corporation mining in the archive";
}
