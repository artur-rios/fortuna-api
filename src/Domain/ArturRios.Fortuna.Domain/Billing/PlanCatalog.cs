namespace ArturRios.Fortuna.Domain.Billing;

/// <summary>The allowances and Moneta codes of the plans (§4.13.1). Prices are Moneta's, never here.</summary>
public static class PlanCatalog
{
    private const long OneGibibyte = 1_073_741_824L;

    public static IReadOnlyList<string> Codes { get; } = ["sync", "sync-open-finance"];

    public static long AttachmentBytes(Plan plan)
    {
        Ensure(plan);

        return OneGibibyte;
    }

    public static int Connections(Plan plan) => plan switch
    {
        Plan.Sync => 0,
        Plan.SyncOpenFinance => 5,
        _ => throw new ArgumentOutOfRangeException(nameof(plan))
    };

    public static bool IncludesOpenFinance(Plan plan) => Connections(plan) > 0;

    public static string Code(Plan plan) => plan switch
    {
        Plan.Sync => "sync",
        Plan.SyncOpenFinance => "sync-open-finance",
        _ => throw new ArgumentOutOfRangeException(nameof(plan))
    };

    /// <summary>Parses a Moneta plan code; codes are exact, so case differences are refused.</summary>
    public static bool TryParseCode(string? code, out Plan plan)
    {
        switch (code)
        {
            case "sync":
                plan = Plan.Sync;

                return true;
            case "sync-open-finance":
                plan = Plan.SyncOpenFinance;

                return true;
            default:
                plan = default;

                return false;
        }
    }

    private static void Ensure(Plan plan)
    {
        if (!Enum.IsDefined(plan))
        {
            throw new ArgumentOutOfRangeException(nameof(plan));
        }
    }
}
