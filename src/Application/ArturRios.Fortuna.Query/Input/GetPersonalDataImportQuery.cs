using ArturRios.Mediator.Query;

namespace ArturRios.Fortuna.Query.Input;

public sealed class GetPersonalDataImportQuery : BaseQuery
{
    public Guid JobId { get; set; }
}
