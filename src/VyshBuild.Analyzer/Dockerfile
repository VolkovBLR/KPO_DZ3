FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY src/VyshBuild.Analyzer/VyshBuild.Analyzer.csproj src/VyshBuild.Analyzer/
RUN dotnet restore src/VyshBuild.Analyzer/VyshBuild.Analyzer.csproj
COPY src/VyshBuild.Analyzer/ src/VyshBuild.Analyzer/
WORKDIR /src/src/VyshBuild.Analyzer
RUN dotnet publish -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8082
EXPOSE 8082
ENTRYPOINT ["dotnet", "VyshBuild.Analyzer.dll"]
