using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;

namespace TaunTour.Api;

public record NewOffer(Guid RequestId, Guid RoomId, int Quantity, decimal UnitPrice, string CurrencyCode, string? Details, DateTime ValidUntil);
public record Confirm(string ConfirmationNumber, decimal TotalCost);
record Accepted(Guid RequestId, Guid CustomerId, Guid HotelId, DateTime CheckInDate, DateTime CheckOutDate,
    decimal TotalPrice, string CurrencyCode, Guid RoomId, int Quantity);

public static class Agency
{
    public static void MapAgency(this WebApplication app)
    {
        var g = app.MapGroup("/agency").RequireAuthorization("Agency");

        // Open requests are shared between agencies; no customer identity is exposed here.
        g.MapGet("/requests", async (SqlConnection db) => await db.QueryAsync(@"
SELECT r.RequestId,r.RequestNumber,r.HotelId,h.HotelName,r.CheckInDate,r.CheckOutDate,r.Adults,r.Children,x.RoomTypeId,x.Quantity
FROM BookingRequests r JOIN Hotels h ON h.HotelId=r.HotelId JOIN BookingRequestRooms x ON x.RequestId=r.RequestId
WHERE r.RequestType='Hotel' AND r.RequestStatus='Pending'
  AND NOT EXISTS(SELECT 1 FROM Offers o WHERE o.RequestId=r.RequestId AND o.OfferStatus='Accepted')
ORDER BY r.CreatedAt DESC"));

        g.MapGet("/offers", async (ClaimsPrincipal user, SqlConnection db) => await db.QueryAsync(
            "SELECT OfferId,RequestId,TotalPrice,CurrencyCode,OfferStatus,ValidUntil FROM Offers WHERE AgencyId=@a ORDER BY CreatedAt DESC",
            new { a = user.Id("agencyId") }));

        g.MapPost("/offers", async (NewOffer o, ClaimsPrincipal user, SqlConnection db) =>
        {
            if (o.Quantity < 1 || o.UnitPrice < 0 || o.ValidUntil <= DateTime.UtcNow) return Results.BadRequest("Invalid offer.");
            // UnitPrice = price of one room for the whole stay.
            var created = await db.ExecuteScalarAsync<int>(@"SET XACT_ABORT ON; BEGIN TRAN;
DECLARE @id uniqueidentifier = NEWID(), @n int = 0;
IF EXISTS(SELECT 1 FROM BookingRequests r JOIN Rooms m ON m.HotelId=r.HotelId AND m.RoomId=@RoomId
          WHERE r.RequestId=@RequestId AND r.RequestStatus='Pending'
          AND NOT EXISTS(SELECT 1 FROM Offers x WHERE x.RequestId=r.RequestId AND x.OfferStatus='Accepted'))
BEGIN
  INSERT Offers(OfferId,AgencyId,RequestId,CreatedByEmployeeId,TotalPrice,CurrencyCode,Details,ValidUntil,OfferStatus)
  VALUES(@id,@agency,@RequestId,@employee,@Quantity*@UnitPrice,@CurrencyCode,@Details,@ValidUntil,'Sent');
  INSERT OfferItems(OfferId,ItemType,RoomId,Description,Quantity,UnitPrice) VALUES(@id,'Room',@RoomId,N'Room',@Quantity,@UnitPrice);
  SET @n=1;
END
COMMIT; SELECT @n;", new { o.RequestId, o.RoomId, o.Quantity, o.UnitPrice, o.CurrencyCode, o.Details, o.ValidUntil,
                agency = user.Id("agencyId"), employee = user.Id("employeeId") });
            return created == 1 ? Results.Ok() : Results.Conflict("Request is closed or the room is from another hotel.");
        });

        // After the hotel confirms: create the reservation and take the rooms from availability.
        g.MapPost("/offers/{id:guid}/confirm", async (Guid id, Confirm body, ClaimsPrincipal user, SqlConnection db) =>
        {
            if (string.IsNullOrWhiteSpace(body.ConfirmationNumber) || body.TotalCost < 0) return Results.BadRequest();
            await db.OpenAsync();
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var a = await db.QuerySingleOrDefaultAsync<Accepted>(@"
SELECT r.RequestId,r.CustomerId,r.HotelId,CAST(r.CheckInDate AS datetime2) CheckInDate,CAST(r.CheckOutDate AS datetime2) CheckOutDate,
       o.TotalPrice,o.CurrencyCode,i.RoomId,i.Quantity
FROM Offers o WITH (UPDLOCK) JOIN BookingRequests r WITH (UPDLOCK) ON r.RequestId=o.RequestId JOIN OfferItems i ON i.OfferId=o.OfferId
WHERE o.OfferId=@id AND o.AgencyId=@agency AND o.OfferStatus='Accepted' AND r.RequestStatus='Pending'",
                new { id, agency = user.Id("agencyId") }, tx);
            if (a is null) return Results.Conflict("No accepted offer waiting for confirmation.");

            var nights = (a.CheckOutDate - a.CheckInDate).Days;
            var updated = await db.ExecuteAsync(@"
UPDATE RoomAvailability SET AvailableUnits-=@Quantity, ReservedUnits+=@Quantity, UpdatedAt=SYSUTCDATETIME()
WHERE RoomId=@RoomId AND AvailableDate>=@CheckInDate AND AvailableDate<@CheckOutDate
  AND AvailableUnits>=@Quantity AND IsClosed=0 AND StopSale=0", a, tx);
            if (updated != nights) return Results.Conflict("Not enough availability for every night."); // disposing tx rolls back

            var reservation = Guid.NewGuid();
            try
            {
                await db.ExecuteAsync(@"
INSERT Reservations(ReservationId,ReservationNumber,RequestId,CustomerId,HotelId,ConfirmationNumber,CheckInDate,CheckOutDate,
 ReservationStatus,TotalCost,TotalSell,ConfirmedByEmployeeId,ReservationType,OfferId,CurrencyCode,AgencyId)
VALUES(@reservation,@number,@RequestId,@CustomerId,@HotelId,@confirmation,@CheckInDate,@CheckOutDate,
 'Confirmed',@cost,@TotalPrice,@employee,'Hotel',@id,@CurrencyCode,@agency);
INSERT ReservationRooms(ReservationId,RoomId,Quantity,CostAmount,SellAmount) VALUES(@reservation,@RoomId,@Quantity,@cost,@TotalPrice);
UPDATE BookingRequests SET RequestStatus='Confirmed',UpdatedAt=SYSUTCDATETIME() WHERE RequestId=@RequestId;",
                    new { reservation, number = "RES-" + reservation.ToString("N").ToUpperInvariant(), a.RequestId, a.CustomerId, a.HotelId,
                        a.CheckInDate, a.CheckOutDate, a.TotalPrice, a.CurrencyCode, a.RoomId, a.Quantity,
                        confirmation = body.ConfirmationNumber.Trim(), cost = body.TotalCost, id,
                        employee = user.Id("employeeId"), agency = user.Id("agencyId") }, tx);
            }
            catch (SqlException e) when (e.Number is 2601 or 2627) { return Results.Conflict("Confirmation number already used."); }
            await tx.CommitAsync();
            return Results.Ok(new { reservationId = reservation });
        });
    }
}
