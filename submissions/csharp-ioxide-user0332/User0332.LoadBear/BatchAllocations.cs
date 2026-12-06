using GenHTTP.Api.Protocol;

namespace User0332.LoadBear;

public static class BatchAllocations
{
	public static readonly ReadOnlyMemory<byte> HealthZPath = "/healthz"u8.ToArray();
	public static readonly ReadOnlyMemory<byte> EventsPath = "/events"u8.ToArray();
	public static readonly ReadOnlyMemory<byte> MeTicketsPath = "/me/tickets"u8.ToArray();
	public static readonly ByteString AuthorizationHeaderByteString = new("Authorization");
	public static readonly ByteString LimitQueryByteString = new("limit");
	public static readonly ByteString AfterQueryByteString = new("after");
	public static readonly ByteString CityQueryByteString = new("city");
}