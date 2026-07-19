# Warden - Resilient Service Monitor & Failover Orchestrator

Warden is a background service built with **.NET 10**. It acts as an automated orchestrator designed to monitor the health of critical system components and automatically trigger failover mechanisms when a primary service crashes or becomes unresponsive.

> **Note:** Warden is designed strictly as an orchestrator and monitor. It does **not** create, provision, or install services. All monitored targets (Windows Services, Docker Containers) must already exist and be configured on the host machine. Warden's responsibility is to observe their health, start them, and stop them as needed based on defined failover policies.

## 🚀 Key Features

* **Multi-Target Monitoring:** Warden supports a variety of monitor targets out of the box:
  * **Windows Services:** Deep integration via `ServiceController` to read service states and gracefully start/stop services.
  * **Docker Containers:** Seamless container orchestration and status polling using the `Docker.DotNet` API.
  * **Websites / HTTP Endpoints:** Continuous HTTP/HTTPS ping monitoring to ensure APIs or websites are reachable and returning successful status codes.
* **Intelligent Failover (State Machine Pattern):** Warden relies on a robust State Machine architecture (powered by the `Stateless` library). When a **Main** service goes down, Warden automatically and safely shuts it down (if partially running) and spins up the **Fallback** service. Once the Main service recovers, the system seamlessly transitions back to a healthy state.
* **Instant Email Notifications:** Whenever a service crashes, enters a failover state, or recovers, administrators receive instant email alerts.
* **Local Development Ready:** The email notification system is pre-configured to work seamlessly with **MailHog** for local development and testing without needing a live external SMTP server.

## 🛠️ Technical Highlights

Warden is built with clean architecture and modern software engineering practices in mind—making it highly maintainable and extensible. It serves as an excellent showcase of modern .NET capabilities:

* **.NET 10 & Worker Service:** Utilizes the latest ASP.NET Core `WebApplicationBuilder` combined with a `BackgroundService` worker to ensure the monitoring loops run continuously in the background as a Windows Service.
* **Resilience Engineering (Polly):** Network operations, such as sending SMTP emails, are wrapped in exponential backoff retry policies using `Polly` to guarantee delivery even during transient network dropouts.
* **Dependency Injection (DI):** Heavy utilization of .NET's native DI container. Monitor targets are generated dynamically using a `MonitorTargetFactory`, ensuring the `Worker` remains completely decoupled from the specific implementation details of the monitoring targets.
* **Clean Exception Handling:** Designed with fault tolerance in mind. Unhandled exceptions during health checks or startup commands are properly caught, logged via `Serilog`, and propagated correctly to the state machine so the system never deadlocks.
* **Asynchronous by Default:** Uses `async/await` and `CancellationToken` throughout the entire codebase, ensuring the service remains highly performant and responsive without blocking threads.

## ⚙️ Configuration Example

Warden is driven by a clean, declarative configuration file (`appsettings.json`):

```json
"MonitorSettings": {
  "Smtp": {
    "Host": "localhost",
    "Port": 1025,
    "FromEmail": "warden@local",
    "ToEmail": "admin@local"
  },
  "MonitorPairs": [
    {
      "Name": "OrderService",
      "Main": {
        "Type": "WindowsService",
        "ServiceName": "OrderService.Main",
        "HealthCheckUrl": "http://localhost:5001/health"
      },
      "Fallback": {
        "Type": "WindowsService",
        "ServiceName": "OrderService.Fallback"
      },
      "HealthCheckIntervalSeconds": 5
    },
    {
      "Name": "GooglePing",
      "Main": {
        "Type": "Ping",
        "HealthCheckUrl": "https://www.google.com"
      },
      "Fallback": {
        "Type": "None"
      },
      "HealthCheckIntervalSeconds": 60
    }
  ]
}
```
