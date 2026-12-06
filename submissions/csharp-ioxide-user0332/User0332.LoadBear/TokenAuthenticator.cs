using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using GenHTTP.Api.Protocol;

namespace User0332.LoadBear;

public sealed class TokenAuthenticator(string secret)
{
	private readonly byte[] _secret = Encoding.UTF8.GetBytes(secret);

	public AuthenticationResult Authenticate(IRequest request)
	{
		var header = request.Header.Headers.GetEntry(BatchAllocations.AuthorizationHeaderByteString);
		if (!header.HasValue)
		{
			return AuthenticationResult.Failure(RequestError.MissingToken);
		}

		ReadOnlySpan<byte> authorization = header.Value.Bytes.Span;
		if (!authorization.StartsWith("Bearer "u8))
		{
			return AuthenticationResult.Failure(RequestError.MissingToken);
		}

		ReadOnlySpan<byte> token = authorization["Bearer ".Length..];
		var firstSeparator = token.IndexOf((byte)'.');
		if (firstSeparator <= 0)
		{
			return AuthenticationResult.Failure(RequestError.InvalidToken);
		}

		var remaining = token[(firstSeparator + 1)..];
		var secondSeparatorOffset = remaining.IndexOf((byte)'.');
		if (secondSeparatorOffset <= 0)
		{
			return AuthenticationResult.Failure(RequestError.InvalidToken);
		}

		var secondSeparator = firstSeparator + 1 + secondSeparatorOffset;
		ReadOnlySpan<byte> userIdBytes = token[..firstSeparator];
		ReadOnlySpan<byte> expiryBytes = token[(firstSeparator + 1)..secondSeparator];
		ReadOnlySpan<byte> signatureBytes = token[(secondSeparator + 1)..];

		if (!TryParsePositiveInteger(userIdBytes, out var userId)
			|| !TryParseUnsignedInteger(expiryBytes, out var expiry)
			|| !IsLowerHexSignature(signatureBytes))
		{
			return AuthenticationResult.Failure(RequestError.InvalidToken);
		}

		Span<byte> expectedSignature = stackalloc byte[32];
		HMACSHA256.HashData(_secret, token[..secondSeparator], expectedSignature);

		Span<byte> suppliedSignature = stackalloc byte[32];
		DecodeLowerHex(signatureBytes, suppliedSignature);

		if (!CryptographicOperations.FixedTimeEquals(expectedSignature, suppliedSignature)
			|| expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
		{
			return AuthenticationResult.Failure(RequestError.InvalidToken);
		}

		return AuthenticationResult.Success(userId);
	}

	private static bool TryParsePositiveInteger(ReadOnlySpan<byte> value, out long number)
	{
		if (value.Length == 0 || value[0] is < (byte)'1' or > (byte)'9')
		{
			number = 0;
			return false;
		}

		return TryParseDigits(value, out number);
	}

	private static bool TryParseUnsignedInteger(ReadOnlySpan<byte> value, out long number)
	{
		if (value.Length == 0)
		{
			number = 0;
			return false;
		}

		return TryParseDigits(value, out number);
	}

	private static bool TryParseDigits(ReadOnlySpan<byte> value, out long number)
	{
		for (var index = 0; index < value.Length; index++)
		{
			if (value[index] is < (byte)'0' or > (byte)'9')
			{
				number = 0;
				return false;
			}
		}

		return Utf8Parser.TryParse(value, out number, out var consumed)
			&& consumed == value.Length;
	}

	private static bool IsLowerHexSignature(ReadOnlySpan<byte> signature)
	{
		if (signature.Length != 64)
		{
			return false;
		}

		foreach (var character in signature)
		{
			if (character is not (>= (byte)'0' and <= (byte)'9')
				and not (>= (byte)'a' and <= (byte)'f'))
			{
				return false;
			}
		}

		return true;
	}

	private static void DecodeLowerHex(ReadOnlySpan<byte> source, Span<byte> destination)
	{
		for (var index = 0; index < destination.Length; index++)
		{
			var high = HexValue(source[index * 2]);
			var low = HexValue(source[index * 2 + 1]);
			destination[index] = (byte)((high << 4) | low);
		}
	}

	private static int HexValue(byte character) =>
		character <= (byte)'9' ? character - '0' : character - 'a' + 10;
}

public readonly record struct AuthenticationResult(bool IsAuthenticated, long UserId, RequestError Error)
{
	public static AuthenticationResult Success(long userId) => new(true, userId, RequestError.None);

	public static AuthenticationResult Failure(RequestError error) => new(false, 0, error);
}
