using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExtractionShooter.Server.Infrastructure;

public class AuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "ApplicationAuthentication";

    private readonly IWebHostEnvironment _environment;
    private readonly IConfiguration _configuration;

    public AuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IWebHostEnvironment environment,
        IConfiguration configuration)
        : base(options, logger, encoder)
    {
        _environment = environment;
        _configuration = configuration;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (_environment.IsDevelopment())
        {
            return Task.FromResult(AuthenticateLocalDevelopmentUser());
        }

        return Task.FromResult(AuthenticateResult.Fail("Cloud authentication is not configured yet."));
    }

    private AuthenticateResult AuthenticateLocalDevelopmentUser()
    {
        var userId = _configuration["Authentication:LocalDevelopment:UserId"] ?? "local-development-user";
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim("sub", userId),
            new Claim(ClaimTypes.Name, "Local Development User")
        };

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);

        return AuthenticateResult.Success(ticket);
    }
}