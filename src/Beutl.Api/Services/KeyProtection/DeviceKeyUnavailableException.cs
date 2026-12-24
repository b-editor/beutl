namespace Beutl.Api.Services.KeyProtection;

// The saved sign-in cannot be used here, because its key could not be decrypted or does not work: the user refused, the
// keyring is not there, the computer's chip was reset, or the file comes from another computer or account. Signing in again
// replaces it.
internal sealed class DeviceKeyUnavailableException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
