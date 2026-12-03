# Changelog

This file lists the important changes for everyone who uses Warden. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Added

- **Automatic recovery:** After a failover, Warden starts the main service again and returns to it once it is stable. The pauses between failed attempts grow. This can be turned off for each pair (`AutomaticRecovery`).
- **Monitoring of the fallback:** If the active fallback fails or hangs, Warden restarts it and sends an email. If both services are running, Warden stops the fallback.
- **Maintenance mode:** During maintenance, Warden only checks the services. It is controlled with the file `maintenance.txt` and does not need a restart.
- **Encrypted emails with a login**, for mail servers outside of your own network
- **Protection against a flood of emails:** If an alert is repeated often, Warden sends the further ones together in one email.
- **No lost alerts:** If the mail server is down, Warden keeps trying for 24 hours, even if it is restarted in the meantime.
- **History:** Warden saves every change of a pair's state with its time and reason. The API returns it with `/api/v1/pairs/{name}/history`, also after a restart.
- **Restart during an outage:** Warden continues an outage or a maintenance after a restart and does not repeat its alerts. If the main service still fails, it repeats the failover, because a restart of the server may have started both services. Before, it began from the start: It sent "MAIN SERVICE CRASHED" again, or "SERVICE RECOVERED" was missing. After a break of more than one hour, it still begins from the start.
- **Check of the mail server:** When Warden starts and then once a day, it connects and logs in without sending an email. `/health` shows why this fails.
- **Log files**, also if Warden runs as a Windows service. They show every change of a pair's state.
- **More health checks:** `/health` and `/health/ready` show whether all pairs are monitored, and `/health/live` shows whether Warden answers. The API also shows since when a pair has been in its state and when it was last checked.
- **Docker health checks:** If a container has its own health check, Warden uses its result.
- **Dependent Windows services:** After the recovery, Warden starts those that Windows had stopped together with the main service.
- **Linux:** Warden can monitor containers and URLs on Linux as well.
- **Demo:** Docker Compose starts a small shop that shows an outage, the failover and the return to the main server.

### Changed

- Warden needs the .NET 11 and ASP.NET Core 11 runtimes, version 11.0.0 or later. On x64 servers, the processor must support the x86-64-v2 instructions.
- If no pair can be monitored, Warden ends with an error code, so systemd or Docker can start it again. Before, the exit code was 0.
- Warden saves its data in the folder `data` next to `Warden.exe`, so its account needs write access there.
- The API documentation uses OpenAPI 3.2.
- The checks begin at regular intervals (`HealthCheckIntervalSeconds`). Before, this time only began after each check. With the defaults, the failover for a service that hangs now takes 15 seconds instead of 25.
- Warden only switches after several failed checks in a row (`FailureThreshold`, 3 by default). Before, a single one was enough.
- During the automatic recovery, the main service and the fallback run at the same time. If this is not possible, set `AutomaticRecovery` to `false`.
- Warden checks its configuration when it starts. If there is a mistake, for example a misspelled setting, it does not start. Only the types `WindowsService`, `Docker`, `Ping` and `None` are valid. Before, every type that contained "windows" or "docker" was accepted.
- `/health` now returns JSON. Its status code is 503 if a pair is not monitored.
- The API documentation is only available in development.
- For local development, Mailpit replaces MailHog on the same ports.

### Fixed

- Stopping Warden during a health check no longer causes a failover.
- If a check itself fails, for example because Docker cannot be reached, it now counts as a failed check. Before, there was no failover in this case.
- Services and containers that hang while starting or stopping count as failed after `PendingTimeoutSeconds` (60 by default).
- Warden only reports a service as stopped when it has really stopped. Before, it did not stop paused services or services that were changing their status, but reported no error.
- If something else starts a Windows service again while Warden is stopping it, Warden reports this at once. Before, it waited for 30 seconds and did not check the pair during this time.
- Docker gets enough time to stop a container, for example a database.
- Paused services and containers are continued instead of failing to start.
- Emails name the reason if a service or container cannot be started or stopped.
- Warden reads its settings from its own folder, no matter in which folder it is started. Another folder can still be set with `--contentRoot`. Before, it could start without any pairs and monitor nothing, for example with systemd.
- Warden starts again. Before, two mistakes prevented this: Some services could not be created, and a file was missing in the published app.

### Security

- Updated packages with known vulnerabilities
- The README describes how to install Warden in a protected folder. In a folder that every user can change, others could replace `Warden.exe`, which has full access to the computer.

## First version (2026-07-19)

- Monitoring of Windows services, Docker containers and URLs, with a failover to a fallback
- Emails about crashes and recoveries
- REST API with the state of all pairs
