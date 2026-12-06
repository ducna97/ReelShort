namespace ReelShort.Application.Common.Exceptions;

public sealed class UniqueConstraintException : Exception
{
    public UniqueConstraintException(string? constraintName, Exception innerException)
        : base("A unique constraint violation occurred.", innerException)
    {
        ConstraintName = constraintName;
    }

    public string? ConstraintName { get; }
}
