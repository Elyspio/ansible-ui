using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AnsibleUi.Abstractions.Models;

namespace AnsibleUi.Runner;

/// <summary>
///     Verifies a WebAuthn assertion against the passkeys enrolled in the local configuration
///     (WebAuthn Level 3, section 7.2). The signature counter is ignored: synced passkeys keep it at zero,
///     and the caller accepts a challenge only once.
/// </summary>
public sealed class PasskeyVerifier
{
	private const byte UserPresent = 0x01;
	private const byte UserVerified = 0x04;
	private const byte BackupEligible = 0x08;
	private const byte BackedUp = 0x10;
	private const string P256 = "1.2.840.10045.3.1.7";

	private readonly Dictionary<string, PublicKey> _keys = [];
	private readonly byte[] _relyingParty;
	private readonly string _origin;

	public PasskeyVerifier(ApprovalOptions options)
	{
		_origin = options.Origin;
		_relyingParty = SHA256.HashData(Encoding.UTF8.GetBytes(options.RelyingPartyId));
		foreach (var credential in options.Credentials)
		{
			if (Base64Url.EncodeToString(Base64Url.DecodeFromChars(credential.Id)) != credential.Id || credential.Id.Length == 0)
				throw new InvalidDataException("Approval:Credentials:Id must be base64url");
			var encoded = Convert.FromBase64String(credential.PublicKey);
			var key = PublicKey.CreateFromSubjectPublicKeyInfo(encoded, out var read);
			if (read != encoded.Length || !IsSupported(key)) throw new InvalidDataException("Unsupported passkey public key");
			_keys.Add(credential.Id, key);
		}
	}

	private static bool IsSupported(PublicKey key)
	{
		using var ec = key.GetECDsaPublicKey();
		if (ec is not null) return ec.ExportParameters(false).Curve.Oid.Value == P256;
		using var rsa = key.GetRSAPublicKey();
		return rsa?.KeySize >= 2048;
	}

	/// <exception cref="InvalidDataException">The assertion is malformed or does not match.</exception>
	public void Verify(RevisionProof proof, string challenge)
	{
		if (!_keys.TryGetValue(proof.CredentialId, out var key)) throw new InvalidDataException("Unknown passkey");
		byte[] client, authenticator, signature;
		try
		{
			client = Base64Url.DecodeFromChars(proof.ClientData);
			authenticator = Base64Url.DecodeFromChars(proof.AuthenticatorData);
			signature = Base64Url.DecodeFromChars(proof.Signature);
			using var json = JsonDocument.Parse(client);
			var data = json.RootElement;
			if (data.GetProperty("type").GetString() != "webauthn.get") throw new InvalidDataException("Wrong ceremony");
			if (data.GetProperty("challenge").GetString() != challenge) throw new InvalidDataException("Wrong challenge");
			if (data.GetProperty("origin").GetString() != _origin) throw new InvalidDataException("Wrong origin");
			if ((data.TryGetProperty("crossOrigin", out var cross) && cross.GetBoolean()) || data.TryGetProperty("topOrigin", out _))
				throw new InvalidDataException("Cross-origin approval");
		}
		catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
		{
			throw new InvalidDataException("Malformed proof", ex);
		}

		// rpIdHash (32), flags (1), signature counter (4)
		if (authenticator.Length < 37 || !authenticator.AsSpan(0, 32).SequenceEqual(_relyingParty))
			throw new InvalidDataException("Wrong relying party");
		if ((authenticator[32] & (UserPresent | UserVerified)) != (UserPresent | UserVerified))
			throw new InvalidDataException("User not verified");
		if ((authenticator[32] & (BackupEligible | BackedUp)) == BackedUp) throw new InvalidDataException("Inconsistent backup flags");

		byte[] signed = [.. authenticator, .. SHA256.HashData(client)];
		if (!VerifySignature(key, signed, signature)) throw new InvalidDataException("Invalid signature");
	}

	private static bool VerifySignature(PublicKey key, byte[] data, byte[] signature)
	{
		using var ec = key.GetECDsaPublicKey();
		if (ec is not null) return ec.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
		using var rsa = key.GetRSAPublicKey();
		return rsa!.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
	}
}
