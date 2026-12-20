using System.Security.Cryptography;
using System.Text;
using DocRelay.Identity.Application.Abuse;
using DocRelay.Identity.Infrastructure.Verification;

namespace DocRelay.Identity.Infrastructure.Abuse;

/// <summary>
/// The keyed hash that identifies a client partition in <c>identity.request_quotas</c> without storing the address
/// (ADR-015 Amendment A6, owner decision D1):
/// <c>HMAC-SHA256(K, UTF8(operation) ‖ 0x00 ‖ UTF8(partition))</c> with
/// <c>K = HKDF-SHA256(IKM = active verification-token key, salt = empty, info = "DocRelay.Identity.RequestQuota.v1", 32 bytes)</c>.
/// The <c>info</c> label separates this key from the token HMAC that uses the same key material. A change of the active
/// key starts fresh windows (the accepted development limitation of A1). There is no fallback key: without configured
/// keys this throws, and <see cref="RequestQuota"/> never calls it then.
/// </summary>
public sealed class QuotaPartitionKey(VerificationTokenKeys keys)
{
    public const string Info = "DocRelay.Identity.RequestQuota.v1";

    public byte[] Hash(RequestQuotaOperation operation, string clientPartition)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientPartition);
        return Hash(keys.Active, StorageName(operation), clientPartition);
    }

    /// <summary>The derivation itself, for the known-answer test.</summary>
    public static byte[] Hash(byte[] activeKey, string operation, string clientPartition)
    {
        ArgumentNullException.ThrowIfNull(activeKey);
        var pseudorandomKey = HKDF.Extract(HashAlgorithmName.SHA256, activeKey, []);
        var key = HKDF.Expand(HashAlgorithmName.SHA256, pseudorandomKey, 32, Encoding.UTF8.GetBytes(Info));
        CryptographicOperations.ZeroMemory(pseudorandomKey);
        try
        {
            var input = Encoding.UTF8.GetBytes(operation + "\0" + clientPartition);
            return HMACSHA256.HashData(key, input);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>The value of the <c>operation</c> column (checked by <c>ck_request_quotas_operation</c>).</summary>
    public static string StorageName(RequestQuotaOperation operation) => operation switch
    {
        RequestQuotaOperation.Register => "register",
        RequestQuotaOperation.VerifyEmail => "verify_email",
        RequestQuotaOperation.ResendVerification => "resend_verification",
        RequestQuotaOperation.SignIn => "sign_in",
        RequestQuotaOperation.SignInAccount => "sign_in_account",
        RequestQuotaOperation.SignInAccountClient => "sign_in_account_client",
        RequestQuotaOperation.MfaVerify => "mfa_verify",
        RequestQuotaOperation.StepUpSession => "step_up_session",
        RequestQuotaOperation.MfaConfirmSession => "mfa_confirm_session",
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };
}
