using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using TaunTour.Api;

var builder = WebApplication.CreateBuilder(args);
var keyText = builder.Configuration["Jwt:Key"];
if (string.IsNullOrEmpty(keyText) || keyText.Length < 32)
    throw new InvalidOperationException("Set Jwt:Key (32+ chars) with: dotnet user-secrets or env var Jwt__Key");
var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(keyText));

builder.Services.AddSingleton(key);
builder.Services.AddScoped(_ => new SqlConnection(builder.Configuration.GetConnectionString("Db")));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
    o.TokenValidationParameters = new TokenValidationParameters
    {
        IssuerSigningKey = key, ValidateIssuer = false, ValidateAudience = false
    });
builder.Services.AddAuthorization(o =>
{
    o.AddPolicy("Guest", p => p.RequireClaim("customerId"));
    o.AddPolicy("Agency", p => p.RequireClaim("agencyId"));
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    var scheme = new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http, Scheme = "bearer",
        Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
    };
    o.AddSecurityDefinition("Bearer", scheme);
    o.AddSecurityRequirement(new OpenApiSecurityRequirement { [scheme] = Array.Empty<string>() });
});

var app = builder.Build();
if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }
app.UseAuthentication();
app.UseAuthorization();
app.MapAuth();
app.MapGuest();
app.MapAgency();
app.Run();

public static class ClaimExtensions
{
    public static Guid Id(this ClaimsPrincipal user, string claim) => Guid.Parse(user.FindFirstValue(claim)!);
}
