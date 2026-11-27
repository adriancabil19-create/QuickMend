FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY QuickMend1/QuickMend1.csproj QuickMend1/
RUN dotnet restore QuickMend1/QuickMend1.csproj

COPY QuickMend1/ QuickMend1/
WORKDIR /src/QuickMend1
RUN dotnet publish QuickMend1.csproj --configuration Release --output /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
# Clinic time: "today", ticket times and wait times use Philippine time.
ENV TZ=Asia/Manila
COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "QuickMend1.dll"]
