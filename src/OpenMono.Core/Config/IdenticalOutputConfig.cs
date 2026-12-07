namespace OpenMono.Config;

/// <summary>
/// Knobs for the identical-output tool-loop guard. Nulls mean "use the built-in default"
/// (warn after 3, block after 2 more). An explicit 0 disables that half of the guard
/// (warnAfter=0 disables completely; blockAfter=0 warns but never blocks).
/// </summary>
public sealed class IdenticalOutputConfig
{
    public const int DefaultWarnAfter = 3;
    public const int DefaultBlockAfter = 2;

    public int? WarnAfter { get; set; }
    public int? BlockAfter { get; set; }

    public int WarnAfterOrDefault => WarnAfter ?? DefaultWarnAfter;
    public int BlockAfterOrDefault => BlockAfter ?? DefaultBlockAfter;

    public void MergeFrom(IdenticalOutputConfig source)
    {
        if (source.WarnAfter.HasValue) WarnAfter = source.WarnAfter;
        if (source.BlockAfter.HasValue) BlockAfter = source.BlockAfter;
    }
}
