using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;

namespace TaunTour.Api;

public record Register(string FirstName, string LastName, string Email, string Password);
public record Login(string Email, string Password);
record Account(Guid UserId, string PasswordHash, Guid? CustomerId, Guid? EmployeeId, Guid? AgencyId);

public static class Auth
{
    static readonly PasswordHasher<string> Hasher = new();

    public static void MapAuth(this WebApplication app)
    {
        app.MapPost("/auth/register", async (Register r, SqlConnection db) =>
        {
            if (string.IsNullOrWhiteSpace(r.Email) || string.IsNullOrEmpty(r.Password) || r.Password.Length < 8)
                return Results.BadRequest("Email and a password of 8+ characters are required.");
            var email = r.Email.Trim().ToLowerInvariant();
            try
            {
                await db.ExecuteAsync(@"SET XACT_ABORT ON; BEGIN TRAN;
DECLARE @id uniqueidentifier = NEWID();
INSERT Users(UserId,UserType,FirstName,LastName,Email,PasswordHash) VALUES(@id,'Customer',@FirstName,@LastName,@email,@hash);
INSERT Customers(UserId) VALUES(@id);
COMMIT;", new { r.FirstName, r.LastName, email, hash = Hasher.HashPassword(email, r.Password) });
            }
            catch (SqlException e) when (e.Number is 2601 or 2627) { return Results.Conflict("Email already registered."); }
            return Results.Ok();
        });

        app.MapPost("/auth/login", async (Login l, SqlConnection db, SymmetricSecurityKey key) =>
        {
            var email = (l.Email ?? "").Trim().ToLowerInvariant();
            var a = await db.QuerySingleOrDefaultAsync<Account>(@"
SELECT u.UserId,u.PasswordHash,c.CustomerId,e.EmployeeId,e.AgencyId FROM Users u
LEFT JOIN Customers c ON c.UserId=u.UserId AND u.UserType='Customer'
LEFT JOIN Employees e ON e.UserId=u.UserId AND u.UserType='Employee' AND e.IsActive=1
WHERE u.Email=@email AND u.IsActive=1 AND u.PasswordHash IS NOT NULL", new { email });
            if (a is null || Hasher.VerifyHashedPassword(email, a.PasswordHash, l.Password ?? "") == PasswordVerificationResult.Failed)
                return Results.Unauthorized();
            var claims = new List<Claim> { new("sub", a.UserId.ToString()) };
            if (a.CustomerId is Guid c) claims.Add(new("customerId", c.ToString()));
            if (a.AgencyId is Guid g) { claims.Add(new("agencyId", g.ToString())); claims.Add(new("employeeId", a.EmployeeId!.Value.ToString())); }
            var token = new JwtSecurityToken(claims: claims, expires: DateTime.UtcNow.AddHours(8),
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            return Results.Ok(new { token = new JwtSecurityTokenHandler().WriteToken(token) });
        });
    }
}
