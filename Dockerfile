FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props VyshMarket.slnx ./
COPY ApiGateway/ApiGateway.csproj ApiGateway/
COPY Messaging/Messaging.csproj Messaging/
COPY OrdersService/OrdersService.csproj OrdersService/
COPY PaymentsService/PaymentsService.csproj PaymentsService/
RUN dotnet restore VyshMarket.slnx
COPY . ./

FROM build AS gateway-build
RUN dotnet publish ApiGateway/ApiGateway.csproj --no-restore -c Release -o /app

FROM build AS orders-build
RUN dotnet publish OrdersService/OrdersService.csproj --no-restore -c Release -o /app

FROM build AS payments-build
RUN dotnet publish PaymentsService/PaymentsService.csproj --no-restore -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
USER $APP_UID
EXPOSE 8080

FROM runtime AS gateway
COPY --from=gateway-build /app ./
ENTRYPOINT ["dotnet", "ApiGateway.dll"]

FROM runtime AS orders
COPY --from=orders-build /app ./
ENTRYPOINT ["dotnet", "OrdersService.dll"]

FROM runtime AS payments
COPY --from=payments-build /app ./
ENTRYPOINT ["dotnet", "PaymentsService.dll"]
