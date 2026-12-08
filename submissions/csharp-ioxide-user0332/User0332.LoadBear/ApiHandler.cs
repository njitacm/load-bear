using System.Buffers;
using System.Text.Json;
using System.Buffers.Text;
using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;
using GenHTTP.Modules.IO;
using SpanJson;
using SpanJson.Resolvers;

namespace User0332.LoadBear;
public sealed class ApiHandler(EventDatabase database, string tokenSecret) : IHandler
{
	private readonly TokenAuthenticator _authenticator = new(tokenSecret);

	public ValueTask PrepareAsync(IServer server) => ValueTask.CompletedTask;

	public async ValueTask<IResponse?> HandleAsync(IRequest request)
	{
		try
		{
			var response = await DispatchAsync(request);
			if (response.Error != RequestError.None)
			{
				return JsonResponse(request, GetStatusCode(response.Error), new { error = GetErrorMessage(response.Error) });
			}

			return JsonResponse(request, response.StatusCode, response.Payload!);
		}
		catch (Exception error)
		{
			Console.Error.WriteLine(error);
			return JsonResponse(request, 500, new { error = "internal error" });
		}
	}

	private async ValueTask<ApiResult> DispatchAsync(IRequest request)
	{
		var method = request.Header.Method;
		var path = request.Header.Path;

		if (method == RequestMethod.Get && path.Equals(BatchAllocations.HealthZPath))
		{
			try
			{
				database.CheckHealth();
				return ApiResult.Success(200, new { ok = true });
			}
			catch (Exception error)
			{
				return ApiResult.Success(503, new { ok = false, error = error.Message });
			}
		}

		if (path == BatchAllocations.EventsPath && method == RequestMethod.Get)
		{
			var query = request.Header.Query;
			if (!database.TryListEvents(
				GetQueryValue(query, BatchAllocations.LimitQueryByteString),
				GetQueryValue(query, BatchAllocations.AfterQueryByteString),
				GetQueryValue(query, BatchAllocations.CityQueryByteString),
				out var events,
				out var error))
			{
				return ApiResult.Failure(error);
			}

			return ApiResult.Success(200, events!);
		}

		if (path == BatchAllocations.EventsPath && method.Bytes == RequestMethod.Post)
		{
			var authentication = _authenticator.Authenticate(request);
			if (!authentication.IsAuthenticated)
			{
				return ApiResult.Failure(authentication.Error);
			}

			var bodyResult = await TryReadJsonObjectAsync(request);
			if (!bodyResult.Success)
			{
				return ApiResult.Failure(RequestError.MalformedJson);
			}

			using var document = bodyResult.Document!;
			if (!TryValidateEventBody(document.RootElement, out var input, out var validationError))
			{
				return ApiResult.Failure(validationError);
			}

			var created = database.CreateEvent(
				authentication.UserId,
				input.Title,
				input.City,
				input.StartsAt,
				input.Capacity);
			return ApiResult.Success(201, new { @event = created });
		}

		if (TryReadRsvpPath(path.Bytes.Span, out var rsvpId))
		{
			var authentication = _authenticator.Authenticate(request);
			if (!authentication.IsAuthenticated)
			{
				return ApiResult.Failure(authentication.Error);
			}

			if (!TryParseEventId(rsvpId, out var eventId))
			{
				return ApiResult.Failure(RequestError.InvalidEventId);
			}

			if (method == RequestMethod.Put)
			{
				if (!database.TryRsvp(authentication.UserId, eventId, out var result, out var error))
				{
					return ApiResult.Failure(error);
				}

				return ApiResult.Success(
					result.Created ? 201 : 200,
					new { event_id = result.EventId, attending = true, created = result.Created });
			}

			if (method == RequestMethod.Delete)
			{
				if (!database.TryCancelRsvp(
					authentication.UserId,
					eventId,
					out var removed,
					out var error))
				{
					return ApiResult.Failure(error);
				}

				return ApiResult.Success(
					200,
					new { event_id = eventId, attending = false, removed });
			}
		}

		if (method == RequestMethod.Get && TryReadEventPath(path.Bytes.Span, out var rawEventId))
		{
			if (!TryParseEventId(rawEventId, out var eventId))
			{
				return ApiResult.Failure(RequestError.InvalidEventId);
			}

			if (!database.TryGetEvent(eventId, out var eventResponse, out var error))
			{
				return ApiResult.Failure(error);
			}

			return ApiResult.Success(200, new { @event = eventResponse });
		}

		if (method == RequestMethod.Get && path == BatchAllocations.MeTicketsPath)
		{
			var authentication = _authenticator.Authenticate(request);
			if (!authentication.IsAuthenticated)
			{
				return ApiResult.Failure(authentication.Error);
			}

			return ApiResult.Success(200, database.GetTickets(authentication.UserId));
		}

		return ApiResult.Failure(RequestError.NotFound);
	}

	private static async ValueTask<JsonReadResult> TryReadJsonObjectAsync(IRequest request)
	{
		var body = request.GetBody();
		if (body is null)
		{
			return new JsonReadResult(false, default);
		}

		try
		{
			var bytes = await body.AsMemoryAsync();
			var document = JsonDocument.Parse(bytes);
			if (document.RootElement.ValueKind != JsonValueKind.Object)
			{
				document.Dispose();
				return new JsonReadResult(false, default);
			}

			return new JsonReadResult(true, document);
		}
		catch (JsonException)
		{
			return new JsonReadResult(false, default);
		}
	}

	private static bool TryValidateEventBody(
		JsonElement body,
		out NewEventInput input,
		out RequestError error)
	{
		if (!TryGetString(body, "title", out var titleElement))
		{
			input = default;
			error = RequestError.InvalidTitle;
			return false;
		}

		var title = titleElement.GetString()!;
		var trimmedTitle = title.AsSpan().Trim();
		if (trimmedTitle.Length is < 1 or > 120)
		{
			input = default;
			error = RequestError.InvalidTitle;
			return false;
		}

		if (!TryGetString(body, "city", out var cityElement))
		{
			input = default;
			error = RequestError.InvalidCity;
			return false;
		}

		var city = cityElement.GetString()!;
		if (!IsValidCity(city.AsSpan()))
		{
			input = default;
			error = RequestError.InvalidCity;
			return false;
		}

		if (!TryGetString(body, "starts_at", out var startsAtElement))
		{
			input = default;
			error = RequestError.InvalidStartsAt;
			return false;
		}

		var startsAt = startsAtElement.GetString()!;
		if (!IsValidStartsAt(startsAt.AsSpan()))
		{
			input = default;
			error = RequestError.InvalidStartsAt;
			return false;
		}

		if (!body.TryGetProperty("capacity", out var capacityElement)
			|| capacityElement.ValueKind != JsonValueKind.Number
			|| !capacityElement.TryGetInt32(out var capacity)
			|| capacity is < 1 or > 10000)
		{
			input = default;
			error = RequestError.InvalidCapacity;
			return false;
		}

		var normalizedTitle = trimmedTitle.SequenceEqual(title.AsSpan())
			? title
			: trimmedTitle.ToString();
		input = new NewEventInput(normalizedTitle, city, startsAt, capacity);
		error = RequestError.None;
		return true;
	}

	private static bool TryGetString(JsonElement body, string name, out JsonElement value)
	{
		if (body.TryGetProperty(name, out var element)
			&& element.ValueKind == JsonValueKind.String)
		{
			value = element;
			return true;
		}

		value = default;
		return false;
	}

	private static ByteString? GetQueryValue(IRequestQuery query, ByteString name)
	{
		var value = query.GetEntry(name);
		return value is { } entry && !entry.Bytes.IsEmpty ? entry : null;
	}

	private static bool IsValidCity(ReadOnlySpan<char> city)
	{
		if (city.Length is < 1 or > 32)
		{
			return false;
		}

		var needsLetter = true;
		foreach (var character in city)
		{
			if (character is >= 'a' and <= 'z')
			{
				needsLetter = false;
			}
			else if (character == '-' && !needsLetter)
			{
				needsLetter = true;
			}
			else
			{
				return false;
			}
		}

		return !needsLetter;
	}

	private static bool IsValidStartsAt(ReadOnlySpan<char> startsAt) =>
		startsAt.Length == 24
		&& HasDigits(startsAt, 0, 4)
		&& startsAt[4] == '-'
		&& HasDigits(startsAt, 5, 2)
		&& startsAt[7] == '-'
		&& HasDigits(startsAt, 8, 2)
		&& startsAt[10] == 'T'
		&& HasDigits(startsAt, 11, 2)
		&& startsAt[13] == ':'
		&& HasDigits(startsAt, 14, 2)
		&& startsAt[16] == ':'
		&& HasDigits(startsAt, 17, 2)
		&& startsAt[19] == '.'
		&& HasDigits(startsAt, 20, 3)
		&& startsAt[23] == 'Z';

	private static bool HasDigits(ReadOnlySpan<char> value, int start, int length)
	{
		for (var index = start; index < start + length; index++)
		{
			if (value[index] is < '0' or > '9')
			{
				return false;
			}
		}

		return true;
	}

	private static bool TryParseEventId(ReadOnlySpan<byte> value, out long eventId)
	{
		if (!IsValidPositiveInteger(value)
			|| !Utf8Parser.TryParse(value, out eventId, out var consumed)
			|| consumed != value.Length)
		{
			eventId = 0;
			return false;
		}

		return true;
	}

	private static bool TryReadRsvpPath(ReadOnlySpan<byte> path, out ReadOnlySpan<byte> eventId)
	{
		const int prefixLength = 8;
		const int suffixLength = 5;
		if (path.Length <= prefixLength + suffixLength
			|| !path.StartsWith("/events/"u8)
			|| !path.EndsWith("/rsvp"u8))
		{
			eventId = [];
			return false;
		}

		eventId = path[prefixLength..^suffixLength];
		return !eventId.Contains((byte)'/');
	}

	private static bool TryReadEventPath(ReadOnlySpan<byte> path, out ReadOnlySpan<byte> eventId)
	{
		const int prefixLength = 8;
		if (path.Length <= prefixLength
			|| !path.StartsWith("/events/"u8))
		{
			eventId = [];
			return false;
		}

		eventId = path[prefixLength..];
		return !eventId.Contains((byte)'/');
	}

	private static bool IsValidPositiveInteger(ReadOnlySpan<byte> value)
	{
		if (value.Length == 0 || value[0] is < (byte)'1' or > (byte)'9')
		{
			return false;
		}

		for (var index = 1; index < value.Length; index++)
		{
			if (value[index] is < (byte)'0' or > (byte)'9')
			{
				return false;
			}
		}

		return true;
	}

	private static IResponse JsonResponse(IRequest request, int statusCode, object payload)
	{
		var content = SpanJson.JsonSerializer.NonGeneric.Utf8
			.SerializeToArrayPool<IncludeNullsOriginalCaseResolver<byte>>(payload);
		PooledJsonStream? stream = null;
		try
		{
			stream = new PooledJsonStream(content);
			var response = request.Respond()
				.Status((ResponseStatus)statusCode)
				.Content(stream, ContentType.ApplicationJson)
				.Build();
			stream = null;
			return response;
		}
		catch
		{
			if (stream is null)
			{
				if (content.Array is { } buffer)
				{
					ArrayPool<byte>.Shared.Return(buffer);
				}
			}
			else
			{
				stream.Dispose();
			}

			throw;
		}
	}

	private static int GetStatusCode(RequestError error) => error switch
	{
		RequestError.NotFound or RequestError.EventNotFound => 404,
		RequestError.MissingToken or RequestError.InvalidToken => 401,
		RequestError.EventFull => 409,
		RequestError.InvalidEventId
			or RequestError.InvalidLimit
			or RequestError.InvalidCursor
			or RequestError.MalformedJson
			or RequestError.InvalidTitle
			or RequestError.InvalidCity
			or RequestError.InvalidStartsAt
			or RequestError.InvalidCapacity => 400,
		_ => 500
	};

	private static string GetErrorMessage(RequestError error) => error switch
	{
		RequestError.NotFound => "not found",
		RequestError.MissingToken => "missing token",
		RequestError.InvalidToken => "invalid token",
		RequestError.InvalidEventId => "invalid event id",
		RequestError.InvalidLimit => "invalid limit",
		RequestError.InvalidCursor => "invalid cursor",
		RequestError.EventNotFound => "event not found",
		RequestError.MalformedJson => "malformed json",
		RequestError.InvalidTitle => "invalid title",
		RequestError.InvalidCity => "invalid city",
		RequestError.InvalidStartsAt => "invalid starts_at",
		RequestError.InvalidCapacity => "invalid capacity",
		RequestError.EventFull => "event is full",
		_ => "internal error"
	};

	private readonly record struct ApiResult(int StatusCode, object? Payload, RequestError Error)
	{
		public static ApiResult Success(int statusCode, object payload) =>
			new(statusCode, payload, RequestError.None);

		public static ApiResult Failure(RequestError error) =>
			new(0, null, error);
	}

	private readonly record struct JsonReadResult(bool Success, JsonDocument? Document);

	private readonly record struct NewEventInput(string Title, string City, string StartsAt, int Capacity);
}
