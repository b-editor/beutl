namespace Beutl.Api.Services;

/// <summary>
/// The user is not signed in, or the signed-in account changed while a request was running.
/// </summary>
public sealed class AuthenticationRequiredException(Exception? innerException = null)
    : Exception("Authentication is required.", innerException);
