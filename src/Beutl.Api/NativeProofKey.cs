using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beutl.Api.Services.KeyProtection;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api;

// The P-256 key that a sign-in's tokens are bound to (RFC 9449), as text: a key in the chip of this computer as ChipKeys
// writes it, or, without such a chip, the private key itself (PKCS #8 in Base64). A chip takes tens of milliseconds for
// each call here, and longer while others wait for it too, so none belongs on the UI thread.
internal static class NativeProofKey
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(NativeProofKey));

    public static string Create()
    {
        if (ChipKeys.Default is { } chip)
        {
            try
            {
                string inChip = chip.Create();
                // Tried now, as a sign-in could not be finished with a key that does not work.
                Check(inChip);
                s_logger.LogInformation("The key of the sign-in was made in this computer's chip ({Chip}).", chip.Name);
                return inChip;
            }
            catch (Exception ex)
            {
                s_logger.LogInformation(
                    ex,
                    "This computer has no chip that can hold the key of the sign-in. Beutl makes the key itself."
                );
            }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(key.ExportPkcs8PrivateKey());
    }

    // Throws when the key cannot sign on this computer.
    public static void Check(string privateKey) => Use(privateKey, static key => SignData(key, []));

    public static string Thumbprint(string privateKey) =>
        Use(privateKey, static key => Hash(JsonSerializer.Serialize(PublicKey(key))));

    // When the chip fails, throws what a caller expects of a request that could not be sent.
    public static async Task<string> SignAsync(
        string privateKey,
        HttpMethod method,
        Uri uri,
        string? accessToken,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await Task.Run(() => Sign(privateKey, method, uri, accessToken), cancellationToken)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (CryptographicException ex)
        {
            throw new HttpRequestException("The key of the sign-in could not sign the request.", ex);
        }
    }

    public static string Sign(string privateKey, HttpMethod method, Uri uri, string? accessToken = null) =>
        Use(privateKey, key => Sign(key, method, uri, accessToken));

    private static string Sign(ECDsa key, HttpMethod method, Uri uri, string? accessToken)
    {
        string header = Encode(
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    typ = "dpop+jwt",
                    alg = "ES256",
                    jwk = PublicKey(key),
                }
            )
        );
        var claims = new Dictionary<string, object>
        {
            ["htm"] = method.Method,
            ["htu"] = new UriBuilder(uri) { Query = "", Fragment = "" }
                .Uri
                .AbsoluteUri,
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["jti"] = Guid.NewGuid().ToString("N"),
        };
        if (accessToken is not null)
            claims["ath"] = Hash(accessToken);
        string payload = Encode(JsonSerializer.SerializeToUtf8Bytes(claims));
        string input = $"{header}.{payload}";
        return $"{input}.{Encode(SignData(key, Encoding.ASCII.GetBytes(input)))}";
    }

    public static string Hash(string value) => Encode(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string Encode(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static T Use<T>(string privateKey, Func<ECDsa, T> use)
    {
        if (ChipKeys.Default is { } chip && chip.Holds(privateKey))
            return chip.Use(privateKey, use);

        int colon = privateKey.IndexOf(':');
        if (colon >= 0)
            throw new CryptographicException($"This computer has no '{privateKey[..colon]}' to open the key with.");

        using ECDsa key = Import(privateKey);
        return use(key);
    }

    private static byte[] SignData(ECDsa key, byte[] data)
    {
        byte[] signature = key.SignData(
            data,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation
        );
        // Chromium found that a TPM now and then returns a signature that is wrong. ChipKeys then has it sign again.
        using ECDsa publicKey = ECDsa.Create(key.ExportParameters(false));
        if (
            !publicKey.VerifyData(
                data,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation
            )
        )
            throw new CryptographicException("The signature does not match the key.");

        return signature;
    }

    private static ECDsa Import(string privateKey)
    {
        var key = ECDsa.Create();
        try
        {
            byte[] bytes = Convert.FromBase64String(privateKey);
            try
            {
                key.ImportPkcs8PrivateKey(bytes, out int read);
                if (read != bytes.Length || key.KeySize != 256)
                    throw new CryptographicException("Invalid device key.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static object PublicKey(ECDsa key)
    {
        ECParameters parameters = key.ExportParameters(false);
        // RFC 7638 requires lexicographically ordered public JWK members.
        return new
        {
            crv = "P-256",
            kty = "EC",
            x = Encode(parameters.Q.X!),
            y = Encode(parameters.Q.Y!),
        };
    }
}
