namespace ArturRios.Fortuna.Shared.Cards;

public interface ICreditCardStatementSettlementStore
{
    Task<CreditCardStatementSettlementResult> SettleAsync(
        CreditCardStatementSettlement settlement,
        CancellationToken cancellationToken);
}

/// <summary>
///     A statement's payment from an account. <paramref name="TransferRole" /> is the role the paying transfer takes
///     its assigned id under: <c>transfer</c> on the settle route, <c>id</c> when a transfer route pays the statement.
/// </summary>
public sealed record CreditCardStatementSettlement(
    Guid UserId,
    Guid StatementId,
    Guid FinancialAccountId,
    decimal Amount,
    DateOnly PaymentDate,
    DateTimeOffset CreatedAt,
    string TransferRole = "transfer");

public enum CreditCardStatementSettlementOutcome
{
    Succeeded = 1,
    StatementNotFound = 2,
    FinancialAccountNotFound = 3,
    StatementOpen = 4,
    StatementAlreadySettled = 5,
    ExchangeRateUnavailable = 6,
    ConvertedAmountTooSmall = 7
}

public sealed record CreditCardStatementSettlementResult(
    CreditCardStatementSettlementSnapshot? Settlement,
    CreditCardStatementSettlementOutcome Outcome);

public sealed record CreditCardStatementSettlementSnapshot(
    Guid StatementId,
    string Status,
    Guid TransferId,
    Guid OutboundTransactionId,
    Guid InboundTransactionId,
    Guid FinancialAccountId,
    decimal PaymentAmount,
    string PaymentCurrencyCode,
    decimal AppliedAmount,
    string CreditCardCurrencyCode,
    decimal StatementAmountDue,
    decimal RemainingBalance,
    Guid? CarryStatementId,
    decimal CreditAmount,
    decimal? AppliedRate,
    DateOnly? RateDate,
    DateOnly PaymentDate)
{
    /// <summary>When the paying transfer was recorded: a payment sent again answers its first application's time.</summary>
    public DateTimeOffset? CreatedAt { get; init; }
}
