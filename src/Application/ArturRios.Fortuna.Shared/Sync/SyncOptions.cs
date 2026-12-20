namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
/// The local copy settings: whether the server keeps a change journal for the apps' local copies, how many days a
/// deletion marker is kept, and how many days the receipt of a replayed write is kept.
/// </summary>
public sealed record SyncOptions(bool Enabled, int TombstoneDays, int ReceiptDays)
{
    public const int DefaultTombstoneDays = 180;
    public const int DefaultReceiptDays = 90;

    public static SyncOptions Disabled { get; } = new(false, DefaultTombstoneDays, DefaultReceiptDays);
}
