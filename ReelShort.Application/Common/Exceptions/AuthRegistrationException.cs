namespace ReelShort.Application.Common.Exceptions;

public sealed class AuthRegistrationException : Exception
{
    public AuthRegistrationException(string message, int statusCode = 400) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
