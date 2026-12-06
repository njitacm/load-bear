using System.Runtime.Serialization;

namespace User0332.LoadBear;

public sealed record EventResponse(
	[property: DataMember(Name = "id")] long Id,
	[property: DataMember(Name = "title")] string Title,
	[property: DataMember(Name = "city")] string City,
	[property: DataMember(Name = "starts_at")] string StartsAt,
	[property: DataMember(Name = "capacity")] int Capacity,
	[property: DataMember(Name = "attending")] long Attending,
	[property: DataMember(Name = "seats_left")] long SeatsLeft,
	[property: DataMember(Name = "host")] string Host);

public sealed record EventDetailResponse(
	[property: DataMember(Name = "id")] long Id,
	[property: DataMember(Name = "title")] string Title,
	[property: DataMember(Name = "city")] string City,
	[property: DataMember(Name = "starts_at")] string StartsAt,
	[property: DataMember(Name = "capacity")] int Capacity,
	[property: DataMember(Name = "attending")] long Attending,
	[property: DataMember(Name = "seats_left")] long SeatsLeft,
	[property: DataMember(Name = "host")] string Host,
	[property: DataMember(Name = "recent_attendees")] IReadOnlyList<string> RecentAttendees);

public sealed record TicketResponse(
	[property: DataMember(Name = "ticket_id")] long TicketId,
	[property: DataMember(Name = "created_at")] string CreatedAt,
	[property: DataMember(Name = "event")] EventResponse Event);

public sealed record TicketsResponse(
	[property: DataMember(Name = "tickets")] IReadOnlyList<TicketResponse> Tickets);

public sealed record EventsResponse(
	[property: DataMember(Name = "events")] IReadOnlyList<EventResponse> Events,
	[property: DataMember(Name = "next_after")] long? NextAfter);

public enum RequestError
{
	None,
	NotFound,
	MissingToken,
	InvalidToken,
	InvalidEventId,
	InvalidLimit,
	InvalidCursor,
	EventNotFound,
	MalformedJson,
	InvalidTitle,
	InvalidCity,
	InvalidStartsAt,
	InvalidCapacity,
	EventFull
}
