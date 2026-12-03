# Build:  docker build -t pocketchameleon-server .
# Run:    docker run -p 8080:8080 \
#           -e Cognito__Region=... -e Cognito__UserPoolId=... -e Cognito__AppClientId=... \
#           pocketchameleon-server

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first so the package layer is cached between code changes.
COPY server.csproj ./
RUN dotnet restore

COPY . ./
RUN dotnet publish server.csproj -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app ./

# The aspnet image listens on 8080 and runs as the non-root "app" user by default.
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
USER app

ENTRYPOINT ["dotnet", "server.dll"]
