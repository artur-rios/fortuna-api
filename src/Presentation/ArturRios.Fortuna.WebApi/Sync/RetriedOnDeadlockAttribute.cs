namespace ArturRios.Fortuna.WebApi.Sync;

/// <summary>
///     Marks a controller or action whose route the core also answers: its command writes the database alone (object
///     storage it compensates), so <see cref="Controllers.FortunaController" /> runs it once more when a deadlock aborts
///     it. A server-only command is never marked: it can call an outside service (Pluggy, the billing provider) before
///     it writes, and a second run would repeat that call. <c>DeadlockRetryRouteTests</c> checks the marks against the
///     core's exclusions in native/fortuna-core/build.rs.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
public sealed class RetriedOnDeadlockAttribute : Attribute;
