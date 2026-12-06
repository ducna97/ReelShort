namespace ReelShort.Application.Common.Exceptions;

public sealed class AuthSessionException : Exception
{
    public AuthSessionException(string message, int statusCode = 401) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
