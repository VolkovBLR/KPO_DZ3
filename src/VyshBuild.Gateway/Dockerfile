FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY src/VyshBuild.Gateway/VyshBuild.Gateway.csproj src/VyshBuild.Gateway/
RUN dotnet restore src/VyshBuild.Gateway/VyshBuild.Gateway.csproj
COPY src/VyshBuild.Gateway/ src/VyshBuild.Gateway/
WORKDIR /src/src/VyshBuild.Gateway
RUN dotnet publish -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "VyshBuild.Gateway.dll"]
