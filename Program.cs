using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace PocketChamelion
{
    public static class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Services
                .AddControllers()
                .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
            builder.Services.AddHostedService<MatchmakingController.MatchCleanupService>();

            if (!AddCognitoAuthentication(builder))
            {
                // Exit cleanly rather than throwing: an unhandled exception at startup can leave
                // the process hanging inside a container instead of exiting.
                Environment.ExitCode = 1;
                return;
            }

            var app = builder.Build();
            var contentTypeProvider = new FileExtensionContentTypeProvider();
            contentTypeProvider.Mappings[".pck"] = "application/octet-stream";

            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            app.Run();
        }

        /// <summary>
        /// Requires a valid Cognito user pool access token on every endpoint.
        /// Configure via the "Cognito" section (appsettings, or env vars such as Cognito__UserPoolId).
        /// </summary>
        private static bool AddCognitoAuthentication(WebApplicationBuilder builder)
        {
            IConfigurationSection cognito = builder.Configuration.GetSection("Cognito");
            string? region = cognito["Region"];
            string? userPoolId = cognito["UserPoolId"];
            string? appClientId = cognito["AppClientId"];
            if (string.IsNullOrWhiteSpace(region) || string.IsNullOrWhiteSpace(userPoolId) || string.IsNullOrWhiteSpace(appClientId))
            {
                Console.Error.WriteLine("Cognito authentication is not configured. Set Cognito:Region, Cognito:UserPoolId and Cognito:AppClientId");
                return false;
            }

            string issuer = $"https://cognito-idp.{region}.amazonaws.com/{userPoolId}";

            builder.Services
                .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    // Signing keys are fetched from {issuer}/.well-known/openid-configuration.
                    options.Authority = issuer;
                    options.MapInboundClaims = false;
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = issuer,
                        // Cognito access tokens have no "aud"; the app client is in "client_id" (checked below).
                        ValidateAudience = false,
                        ValidateLifetime = true,
                        ValidateIssuerSigningKey = true,
                        NameClaimType = "username",
                    };
                    options.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = context =>
                        {
                            // Browsers / some websocket clients can't set headers on the upgrade request,
                            // so accept the token as ?access_token=... too.
                            if (string.IsNullOrEmpty(context.Token)
                                && context.Request.Query.TryGetValue("access_token", out var token))
                            {
                                context.Token = token;
                            }
                            return Task.CompletedTask;
                        },
                        OnTokenValidated = context =>
                        {
                            var principal = context.Principal;
                            string? tokenUse = principal?.FindFirst("token_use")?.Value;
                            string? clientId = principal?.FindFirst("client_id")?.Value;
                            if (tokenUse != "access")
                            {
                                context.Fail("Expected a Cognito access token.");
                            }
                            else if (clientId != appClientId)
                            {
                                context.Fail("Token was issued for a different app client.");
                            }
                            return Task.CompletedTask;
                        },
                    };
                });

            builder.Services.AddAuthorization(options =>
            {
                // Every endpoint requires a signed-in user unless marked [AllowAnonymous].
                options.FallbackPolicy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build();
            });
            return true;
        }
    }
}
