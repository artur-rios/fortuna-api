namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
/// The local copy settings: whether the server keeps a change journal for the apps' local copies, how many days a
/// deletion marker is kept, and how many days the receipt of a replayed write is kept.
/// </summary>
public sealed record SyncOptions(bool Enabled, int TombstoneDays, int ReceiptDays)
{
    public const int DefaultTombstoneDays = 180;
    public const int DefaultReceiptDays = 90;

    /// <summary>How many records a write's <c>Fortuna-Versions</c> may list before it names its journal range.</summary>
    public const int DefaultVersionsHeaderLimit = 1000;

    /// <summary>The most bytes of a replayed write's answer a receipt keeps.</summary>
    public const int DefaultReceiptBodyLimit = 1024 * 1024;

    public static SyncOptions Disabled { get; } = new(false, DefaultTombstoneDays, DefaultReceiptDays);

    /// <summary>
    ///     The most records (versions plus purged) a write's <c>Fortuna-Versions</c> lists; past it the header names
    ///     the write's range of the account's journal instead, so a bulk write's answer stays a few bytes. Not a
    ///     setting: tests lower it.
    /// </summary>
    public int VersionsHeaderLimit { get; init; } = DefaultVersionsHeaderLimit;

    /// <summary>
    ///     The most bytes of a replayed write's answer kept as its receipt; a longer answer is sent as it is written and
    ///     not kept (a repeat is then answered by the crash rule). Not a setting: tests lower it.
    /// </summary>
    public int ReceiptBodyLimit { get; init; } = DefaultReceiptBodyLimit;

    /// <summary>
    ///     How often a running replay renews its claim, well inside <see cref="ReplayReceipts.ClaimTimeout" />, so only a
    ///     dead delivery's claim goes stale. Not a setting: tests lower it.
    /// </summary>
    public TimeSpan ReceiptClaimRenewal { get; init; } = ReplayReceipts.ClaimRenewal;
}
