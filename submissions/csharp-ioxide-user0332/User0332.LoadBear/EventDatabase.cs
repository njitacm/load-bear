using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Text;
using GenHTTP.Api.Protocol;
using Microsoft.Data.Sqlite;

namespace User0332.LoadBear;

public sealed class EventDatabase
{
	private const long MmapSizeBytes = 160L * 1024 * 1024;
	private const string EventColumns = """
		e.id, e.title, e.city, e.starts_at, e.capacity, u.handle
		""";
	private const string EventTables = "FROM events e JOIN users u ON u.id = e.host_id";

	private readonly string _connectionString;
	private readonly ConcurrentDictionary<long, long> _attendanceCounts = new();
	private readonly ReaderWriterLockSlim _ticketWriteLock = new();

	public EventDatabase(string path)
	{
		_connectionString = new SqliteConnectionStringBuilder
		{
			DataSource = path,
			Mode = SqliteOpenMode.ReadWrite,
			Cache = SqliteCacheMode.Private,
			Pooling = true,
			DefaultTimeout = 10,
			ForeignKeys = true
		}.ToString();
	}

	public void Initialize()
	{
		using var connection = OpenConnection();
		using var command = connection.CreateCommand();
		command.CommandText = "PRAGMA journal_mode = WAL";
		var journalMode = command.ExecuteScalar() as string;
		if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException($"Could not enable SQLite WAL mode: {journalMode}");
		}

		command.CommandText = "PRAGMA mmap_size";
		var effectiveMmapSize = Convert.ToInt64(command.ExecuteScalar());
		if (effectiveMmapSize < MmapSizeBytes)
		{
			Console.Error.WriteLine(
				$"SQLite mmap_size is {effectiveMmapSize} bytes; requested {MmapSizeBytes} bytes.");
		}

		_attendanceCounts.Clear();
		command.CommandText = "SELECT event_id, count(*) FROM tickets GROUP BY event_id";
		using var reader = command.ExecuteReader();
		while (reader.Read())
		{
			_attendanceCounts[reader.GetInt64(0)] = reader.GetInt64(1);
		}
	}

	public void CheckHealth()
	{
		using var connection = OpenConnection();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT 1";
		command.ExecuteScalar();
	}

	public bool TryListEvents(
		ByteString? limitValue,
		ByteString? afterValue,
		ByteString? cityValue,
		out EventsResponse? response,
		out RequestError error)
	{
		if (!TryParseLimit(limitValue, out var limit))
		{
			response = null;
			error = RequestError.InvalidLimit;
			return false;
		}

		using var connection = OpenConnection();

		var conditions = new List<string>();
		using var command = connection.CreateCommand();

		if (afterValue.HasValue)
		{
			var afterBytes = afterValue.Value.Bytes.Span;
			if (!IsValidPositiveInteger(afterBytes)
				|| !Utf8Parser.TryParse(afterBytes, out long cursorId, out var consumed)
				|| consumed != afterBytes.Length)
			{
				response = null;
				error = RequestError.InvalidCursor;
				return false;
			}

			using var cursorCommand = connection.CreateCommand();
			cursorCommand.CommandText = "SELECT starts_at, id FROM events WHERE id = $id";
			cursorCommand.Parameters.AddWithValue("$id", cursorId);
			using var cursorReader = cursorCommand.ExecuteReader();
			if (!cursorReader.Read())
			{
				response = null;
				error = RequestError.InvalidCursor;
				return false;
			}

			conditions.Add("(e.starts_at, e.id) > ($afterStartsAt, $afterId)");
			command.Parameters.AddWithValue("$afterStartsAt", cursorReader.GetString(0));
			command.Parameters.AddWithValue("$afterId", cursorReader.GetInt64(1));
		}

		if (cityValue.HasValue)
		{
			conditions.Add("e.city = $city");
			command.Parameters.AddWithValue("$city", Encoding.UTF8.GetString(cityValue.Value.Bytes.Span));
		}

		command.CommandText = $"SELECT {EventColumns} {EventTables}";
		if (conditions.Count > 0)
		{
			command.CommandText += " WHERE " + string.Join(" AND ", conditions);
		}
		command.CommandText += " ORDER BY e.starts_at, e.id LIMIT $limit";
		command.Parameters.AddWithValue("$limit", limit);

		var events = new List<EventResponse>(limit);
		using var reader = command.ExecuteReader();
		while (reader.Read())
		{
			events.Add(ReadEvent(reader));
		}

		long? nextAfter = events.Count == limit ? events[^1].Id : null;
		response = new EventsResponse(events, nextAfter);
		error = RequestError.None;
		return true;
	}

	public bool TryGetEvent(long eventId, out EventDetailResponse? response, out RequestError error)
	{
		using var connection = OpenConnection();
		return TryLoadEventDetail(connection, eventId, out response, out error);
	}

	public EventDetailResponse CreateEvent(
		long hostId,
		string title,
		string city,
		string startsAt,
		int capacity)
	{
		using var connection = OpenConnection();
		using var command = connection.CreateCommand();
		command.CommandText = """
			INSERT INTO events (host_id, title, city, starts_at, capacity)
			VALUES ($hostId, $title, $city, $startsAt, $capacity)
			RETURNING id
			""";
		command.Parameters.AddWithValue("$hostId", hostId);
		command.Parameters.AddWithValue("$title", title);
		command.Parameters.AddWithValue("$city", city);
		command.Parameters.AddWithValue("$startsAt", startsAt);
		command.Parameters.AddWithValue("$capacity", capacity);

		var eventId = (long)(command.ExecuteScalar()
			?? throw new InvalidOperationException("Event insert did not return an id"));
		if (!TryLoadEventDetail(connection, eventId, out var createdEvent, out _))
		{
			throw new InvalidOperationException("Inserted event could not be loaded");
		}

		return createdEvent!;
	}

	public bool TryRsvp(
		long userId,
		long eventId,
		out RsvpResult result,
		out RequestError error)
	{
		using var connection = OpenConnection();
		_ticketWriteLock.EnterReadLock();
		try
		{
			using var eventCommand = connection.CreateCommand();
			eventCommand.CommandText = "SELECT capacity FROM events WHERE id = $id";
			eventCommand.Parameters.AddWithValue("$id", eventId);
			var capacity = eventCommand.ExecuteScalar();
			if (capacity is null)
			{
				result = default;
				error = RequestError.EventNotFound;
				return false;
			}

			using var existingCommand = connection.CreateCommand();
			existingCommand.CommandText = """
				SELECT 1 FROM tickets WHERE user_id = $userId AND event_id = $eventId
				""";
			existingCommand.Parameters.AddWithValue("$userId", userId);
			existingCommand.Parameters.AddWithValue("$eventId", eventId);
			if (existingCommand.ExecuteScalar() is not null)
			{
				result = new RsvpResult(eventId, Created: false);
				error = RequestError.None;
				return true;
			}

			using var countCommand = connection.CreateCommand();
			countCommand.CommandText = "SELECT count(*) FROM tickets WHERE event_id = $eventId";
			countCommand.Parameters.AddWithValue("$eventId", eventId);
			var attending = (long)(countCommand.ExecuteScalar()
				?? throw new InvalidOperationException("Ticket count query returned no result"));
			if (attending >= Convert.ToInt32(capacity))
			{
				result = default;
				error = RequestError.EventFull;
				return false;
			}
		}
		finally
		{
			_ticketWriteLock.ExitReadLock();
		}

		_ticketWriteLock.EnterWriteLock();
		try
		{
			using var transaction = connection.BeginTransaction(deferred: false);

			using var eventCommand = connection.CreateCommand();
			eventCommand.Transaction = transaction;
			eventCommand.CommandText = "SELECT capacity FROM events WHERE id = $id";
			eventCommand.Parameters.AddWithValue("$id", eventId);
			var capacity = eventCommand.ExecuteScalar();
			if (capacity is null)
			{
				result = default;
				error = RequestError.EventNotFound;
				return false;
			}

			using var existingCommand = connection.CreateCommand();
			existingCommand.Transaction = transaction;
			existingCommand.CommandText = """
				SELECT 1 FROM tickets WHERE user_id = $userId AND event_id = $eventId
				""";
			existingCommand.Parameters.AddWithValue("$userId", userId);
			existingCommand.Parameters.AddWithValue("$eventId", eventId);
			if (existingCommand.ExecuteScalar() is not null)
			{
				transaction.Commit();
				result = new RsvpResult(eventId, Created: false);
				error = RequestError.None;
				return true;
			}

			using var countCommand = connection.CreateCommand();
			countCommand.Transaction = transaction;
			countCommand.CommandText = "SELECT count(*) FROM tickets WHERE event_id = $eventId";
			countCommand.Parameters.AddWithValue("$eventId", eventId);
			var attending = (long)(countCommand.ExecuteScalar()
				?? throw new InvalidOperationException("Ticket count query returned no result"));
			if (attending >= Convert.ToInt32(capacity))
			{
				result = default;
				error = RequestError.EventFull;
				return false;
			}

			using var insertCommand = connection.CreateCommand();
			insertCommand.Transaction = transaction;
			insertCommand.CommandText = "INSERT INTO tickets (user_id, event_id) VALUES ($userId, $eventId)";
			insertCommand.Parameters.AddWithValue("$userId", userId);
			insertCommand.Parameters.AddWithValue("$eventId", eventId);
			insertCommand.ExecuteNonQuery();

			transaction.Commit();
			AdjustAttendanceCount(eventId, 1);
			result = new RsvpResult(eventId, Created: true);
			error = RequestError.None;
			return true;
		}
		finally
		{
			_ticketWriteLock.ExitWriteLock();
		}
	}

	public bool TryCancelRsvp(
		long userId,
		long eventId,
		out bool removed,
		out RequestError error)
	{
		_ticketWriteLock.EnterWriteLock();
		try
		{
			using var connection = OpenConnection();
			using (var existsCommand = connection.CreateCommand())
			{
				existsCommand.CommandText = "SELECT 1 FROM events WHERE id = $id";
				existsCommand.Parameters.AddWithValue("$id", eventId);
				if (existsCommand.ExecuteScalar() is null)
				{
					removed = false;
					error = RequestError.EventNotFound;
					return false;
				}
			}

			using var command = connection.CreateCommand();
			command.CommandText = "DELETE FROM tickets WHERE user_id = $userId AND event_id = $eventId";
			command.Parameters.AddWithValue("$userId", userId);
			command.Parameters.AddWithValue("$eventId", eventId);
			removed = command.ExecuteNonQuery() > 0;
			if (removed)
			{
				AdjustAttendanceCount(eventId, -1);
			}

			error = RequestError.None;
			return true;
		}
		finally
		{
			_ticketWriteLock.ExitWriteLock();
		}
	}

	public TicketsResponse GetTickets(long userId)
	{
		using var connection = OpenConnection();
		using var command = connection.CreateCommand();
		command.CommandText = $"""
			SELECT tk.id, tk.created_at, {EventColumns}
			{EventTables}
			JOIN tickets tk ON tk.event_id = e.id
			WHERE tk.user_id = $userId
			ORDER BY e.starts_at, e.id
			LIMIT 50
			""";
		command.Parameters.AddWithValue("$userId", userId);

		var tickets = new List<TicketResponse>();
		using var reader = command.ExecuteReader();
		while (reader.Read())
		{
			tickets.Add(new TicketResponse(
				reader.GetInt64(0),
				reader.GetString(1),
				ReadEvent(reader, 2)));
		}

		return new TicketsResponse(tickets);
	}

	private bool TryLoadEventDetail(
		SqliteConnection connection,
		long eventId,
		out EventDetailResponse? response,
		out RequestError error)
	{
		EventResponse eventResponse;
		using (var command = connection.CreateCommand())
		{
			command.CommandText = $"SELECT {EventColumns} {EventTables} WHERE e.id = $id";
			command.Parameters.AddWithValue("$id", eventId);
			using var reader = command.ExecuteReader();
			if (!reader.Read())
			{
				response = null;
				error = RequestError.EventNotFound;
				return false;
			}

			eventResponse = ReadEvent(reader);
		}

		var attendees = new List<string>(5);
		using (var command = connection.CreateCommand())
		{
			command.CommandText = """
				SELECT u.handle
				FROM tickets t JOIN users u ON u.id = t.user_id
				WHERE t.event_id = $eventId
				ORDER BY t.id DESC
				LIMIT 5
				""";
			command.Parameters.AddWithValue("$eventId", eventId);
			using var reader = command.ExecuteReader();
			while (reader.Read())
			{
				attendees.Add(reader.GetString(0));
			}
		}

		response = new EventDetailResponse(
			eventResponse.Id,
			eventResponse.Title,
			eventResponse.City,
			eventResponse.StartsAt,
			eventResponse.Capacity,
			eventResponse.Attending,
			eventResponse.SeatsLeft,
			eventResponse.Host,
			attendees);
		error = RequestError.None;
		return true;
	}

	private EventResponse ReadEvent(SqliteDataReader reader, int offset = 0)
	{
		var eventId = reader.GetInt64(offset);
		var capacity = reader.GetInt32(offset + 4);
		var attending = GetAttendanceCount(eventId);
		return new EventResponse(
			eventId,
			reader.GetString(offset + 1),
			reader.GetString(offset + 2),
			reader.GetString(offset + 3),
			capacity,
			attending,
			capacity - attending,
			reader.GetString(offset + 5));
	}

	private SqliteConnection OpenConnection()
	{
		var connection = new SqliteConnection(_connectionString);
		connection.Open();
		using var command = connection.CreateCommand();
		command.CommandText =
			$"PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY; PRAGMA mmap_size = {MmapSizeBytes}";
		command.ExecuteNonQuery();
		return connection;
	}

	private long GetAttendanceCount(long eventId)
	{
		return _attendanceCounts.TryGetValue(eventId, out var count) ? count : 0;
	}

	private void AdjustAttendanceCount(long eventId, long change)
	{
		_attendanceCounts.AddOrUpdate(
			eventId,
			_ => change >= 0
				? change
				: throw new InvalidOperationException($"Attendance count for event {eventId} became negative"),
			(_, current) =>
			{
				var updated = current + change;
				return updated >= 0
					? updated
					: throw new InvalidOperationException($"Attendance count for event {eventId} became negative");
			});
	}

	private static bool TryParseLimit(ByteString? value, out int limit)
	{
		if (!value.HasValue)
		{
			limit = 20;
			return true;
		}

		var bytes = value.Value.Bytes.Span;
		if (!IsValidPositiveInteger(bytes)
			|| !Utf8Parser.TryParse(bytes, out limit, out var consumed)
			|| consumed != bytes.Length
			|| limit > 50)
		{
			limit = 0;
			return false;
		}

		return true;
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
}

public readonly record struct RsvpResult(long EventId, bool Created);
