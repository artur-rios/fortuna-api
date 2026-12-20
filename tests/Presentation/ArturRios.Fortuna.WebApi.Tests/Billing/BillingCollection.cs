namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>
///     Every functional class that turns payments on joins this collection: environment variables are process-wide,
///     so two such classes must never run at once, and other classes must never start with payments on.
/// </summary>
[CollectionDefinition("Billing", DisableParallelization = true)]
public sealed class BillingCollection;
