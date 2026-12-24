namespace Laveyana.AI.Abstractions;

/// <summary>Stable runtime and provider error codes.</summary>
public enum AiErrorCode
{
    InvalidRequest = 1,
    ProviderNotFound = 2,
    ModelNotFound = 3,
    CapabilityNotSupported = 4,
    DuplicateProvider = 5,
    ProviderProtocolViolation = 6,
    AuthenticationRequired = 7,
    AuthorizationDenied = 8,
    ProviderUnavailable = 9,
    RateLimited = 10,
    ProviderFailure = 11
}

/// <summary>An expected domain error. Cancellation uses OperationCanceledException.</summary>
public class AiException : Exception
{
    public AiException(AiErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public AiErrorCode Code { get; }
}
