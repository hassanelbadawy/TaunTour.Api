using System.Data;
using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;

namespace TaunTour.Api;

public record NewRequest(Guid HotelId, Guid RoomTypeId, int Rooms, DateTime CheckIn, DateTime CheckOut, int Adults, int Children, string? Remarks);

public static class Guest
{
    public static void MapGuest(this WebApplication app)
    {
        app.MapGet("/hotels", async (string? city, SqlConnection db) => await db.QueryAsync(
            "SELECT HotelId,HotelName,Country,City,StarRating FROM Hotels WHERE IsActive=1 AND (@city IS NULL OR City=@city) ORDER BY HotelName",
            new { city }));
        app.MapGet("/room-types", async (SqlConnection db) => await db.QueryAsync(
            "SELECT RoomTypeId,RoomTypeName FROM RoomTypes WHERE IsActive=1 ORDER BY DisplayOrder"));

        var g = app.MapGroup("/guest").RequireAuthorization("Guest");

        g.MapPost("/requests", async (NewRequest r, ClaimsPrincipal user, SqlConnection db) =>
        {
            if (r.CheckOut.Date <= r.CheckIn.Date || r.CheckIn.Date < DateTime.UtcNow.Date || r.Adults < 1 || r.Children < 0 || r.Rooms < 1)
                return Results.BadRequest("Invalid dates or counts.");
            var id = Guid.NewGuid();
            await db.ExecuteAsync(@"SET XACT_ABORT ON; BEGIN TRAN;
INSERT BookingRequests(RequestId,RequestNumber,CustomerId,HotelId,CheckInDate,CheckOutDate,Adults,Children,RequestStatus,CustomerRemarks,RequestType)
VALUES(@id,@number,@customer,@HotelId,@checkIn,@checkOut,@Adults,@Children,'Pending',@Remarks,'Hotel');
INSERT BookingRequestRooms(RequestId,RoomTypeId,Quantity) VALUES(@id,@RoomTypeId,@Rooms);
COMMIT;", new { id, number = "REQ-" + id.ToString("N").ToUpperInvariant(), customer = user.Id("customerId"),
                r.HotelId, r.RoomTypeId, r.Rooms, checkIn = r.CheckIn.Date, checkOut = r.CheckOut.Date, r.Adults, r.Children, r.Remarks });
            return Results.Ok(new { requestId = id });
        });

        g.MapGet("/requests", async (ClaimsPrincipal user, SqlConnection db) => await db.QueryAsync(
            "SELECT RequestId,RequestNumber,HotelId,CheckInDate,CheckOutDate,RequestStatus FROM BookingRequests WHERE CustomerId=@c ORDER BY CreatedAt DESC",
            new { c = user.Id("customerId") }));

        g.MapGet("/requests/{id:guid}/offers", async (Guid id, ClaimsPrincipal user, SqlConnection db) => await db.QueryAsync(@"
SELECT o.OfferId,a.AgencyName,o.TotalPrice,o.CurrencyCode,o.Details,o.ValidUntil,o.OfferStatus
FROM Offers o JOIN Agencies a ON a.AgencyId=o.AgencyId JOIN BookingRequests r ON r.RequestId=o.RequestId
WHERE r.RequestId=@id AND r.CustomerId=@c AND o.OfferStatus IN ('Sent','Accepted') ORDER BY o.TotalPrice",
            new { id, c = user.Id("customerId") }));

        g.MapPost("/offers/{id:guid}/accept", async (Guid id, ClaimsPrincipal user, SqlConnection db) =>
        {
            try
            {
                var rows = await db.ExecuteScalarAsync<int>(@"SET XACT_ABORT ON; SET TRANSACTION ISOLATION LEVEL SERIALIZABLE; BEGIN TRAN;
DECLARE @request uniqueidentifier, @n int = 0;
SELECT @request=o.RequestId FROM Offers o WITH (UPDLOCK) JOIN BookingRequests r WITH (UPDLOCK) ON r.RequestId=o.RequestId
WHERE o.OfferId=@id AND r.CustomerId=@c AND o.OfferStatus='Sent' AND o.ValidUntil>SYSUTCDATETIME()
  AND r.RequestStatus IN ('Pending','Assigned','SentToHotel','WaitingReply');
IF @request IS NOT NULL
BEGIN
  UPDATE Offers SET OfferStatus='Accepted' WHERE OfferId=@id; SET @n=1;
  UPDATE Offers SET OfferStatus='Rejected' WHERE RequestId=@request AND OfferId<>@id AND OfferStatus IN ('Draft','Sent');
END
COMMIT; SELECT @n;", new { id, c = user.Id("customerId") });
                return rows == 1 ? Results.Ok() : Results.Conflict("Offer is not available.");
            }
            catch (SqlException e) when (e.Number is 2601 or 2627 or 1205) { return Results.Conflict("Another offer was accepted, or try again."); }
        });
    }
}
