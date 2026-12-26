# Warden – Resilient Service Monitor & Failover Orchestrator

[![CI](https://github.com/meelinaa/Warden/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/meelinaa/Warden/actions/workflows/ci.yml)
[![.NET 11](https://img.shields.io/badge/.NET-11-512BD4)](https://dotnet.microsoft.com/download/dotnet/11.0)
[![License: MIT](https://img.shields.io/badge/license-MIT-brightgreen)](LICENSE)

Warden is a background service built with **.NET 11**. It monitors the health of critical system components and automatically triggers failover when a primary service crashes or becomes unresponsive.

![Overview of the dashboard with six pairs: Two are healthy, and the others are in the states Degraded, FallbackActive, Recovering and Maintenance](images/dashboard-overview.png)

*The [dashboard](#-dashboard) shows all pairs live. All pictures of it show sample data.*

> **Note:** Warden is an orchestrator, not a provisioner. All monitored targets (Windows Services, Docker Containers) must already exist on the host. Warden only observes, starts, and stops them.

---

## 🎬 Demo

A small shop has a main and a fallback server, and Warden monitors both. If the main server fails, users are served by the fallback about 6 seconds later. After about 20 more seconds, Warden starts the main server again. Once it is stable, Warden stops the fallback.

![Recording of the demo: The main server fails, the fallback takes over, and Warden returns to the main server](demo/images/failover.gif)

*A real run. Only the waiting times between the pictures are shortened. The list shows the real times.*

To try it yourself, you only need Docker with Docker Compose:

```bash
# 1. Start the demo (run from repo root). The first start takes a few minutes.
docker compose -f demo/docker-compose.yml up -d --build

# 2. Open http://localhost:8090. Then let the main server fail and watch the page:
docker kill warden-demo-main

# 3. Remove the demo again
docker compose -f demo/docker-compose.yml down
```

Warden sends two emails. You can read them at [http://localhost:8091](http://localhost:8091):

![Emails from Warden: MAIN SERVICE CRASHED and SERVICE RECOVERED](demo/images/emails.png)

- The container of Warden has full access to Docker (`/var/run/docker.sock`), because it has to start and stop containers. Its settings only contain the two servers of the demo.
- In a container, Warden cannot control Windows services. For them, install it as a [Windows service](#-deployment-windows-service).
- The dashboard of Warden is at [http://localhost:8092](http://localhost:8092). The demo has no login, so it only shows the pair.
- `bash demo/test.sh` plays the whole demo and checks every step. The CI does this as well.

---

## 🚀 Key Features

- **Multi-Target Monitoring:** Windows Services, Docker Containers, HTTP/HTTPS endpoints
- **State Machine Failover:** Powered by [`Stateless`](https://github.com/dotnet-state-machine/stateless) – automatic, safe failover from Main to Fallback and back
- **Maintenance Mode:** Pauses all switching for single pairs or for all of them, without a restart
- **Dashboard:** Shows every pair and its state live in the browser, with a timeline of its past by minute, hour, day or month. After a sign-in, pairs can be added and removed, and their emails changed, without a restart.
- **Email Alerts:** Instant notifications on crash, failover, recovery, and fallback failures via MailKit (SMTP). Each pair can have its own recipients, in To or in Bcc, or no emails at all.
- **History and Restart:** Warden saves every state change with its reason. After a restart, it continues an outage or a maintenance without repeating its alerts.
- **REST API:** Real-time status and history of all pairs
- **OpenAPI/Scalar Docs:** Interactive API explorer at `/scalar/v1` (only in development)

---

## 🛠️ Technical Highlights

- **.NET 11 Worker Service** – `BackgroundService` + `WebApplicationBuilder` running as a Windows Service
- **Stateless State Machine** – declarative transition configuration with async entry actions
- **MailKit for SMTP** – recommended by Microsoft instead of `System.Net.Mail.SmtpClient`
- **Polly Resilience Pipeline** – exponential backoff (2s → 4s → 8s) for transient SMTP failures. If the mail server is down for longer, the alerts are kept and sent later.
- **Fire-and-forget email dispatch** – SMTP retries never block the monitoring tick
- **Crash-safe storage** – history as JSON Lines and an atomically replaced checkpoint. Both are saved in the background, so a slow disk never delays a failover.
- **Outbox pattern** – before an email is sent, it is saved together with the state that belongs to it
- **SRP-compliant design** – `PairStateMachine` is decoupled from notification via domain events
- **Architecture tests** – ArchUnitNET checks which layers and libraries each layer may use
- **Blazor dashboard** – interactive server rendering in the same process, with live updates that never slow down the monitoring. Pages with logic of their own have a view model (MVVM), and bUnit tests them.
- **Pairs managed at runtime** – a pair is added or removed without a restart. A change is saved first, and a running switch is completed before a pair is removed.
- **Login without a user database** – a PBKDF2 hash with 600,000 iterations, a cookie that expires after 8 hours, and growing pauses after failed attempts
- **Replaceable clock** – all time limits and pauses use `TimeProvider`, so the tests check exact times without waiting

### New in .NET 11 and C# 15

| Feature | Used for |
|---------|----------|
| `closed` classes | The events of a pair (`PairEvent`). The compiler reports an event that is not handled. |
| `union` types | The types of targets (`TargetDefinition`). Each one only has the settings that it needs, so there is no container without a name. The compiler also reports a type that is not handled. |
| `[with(...)]` in collection expressions | Sets and dictionaries that ignore upper and lower case (`MaintenanceFile`, `Checkpoints`, `PairHistory`), and the size of a list (`HistoryFile`) |
| Writing JSON Lines with `JsonSerializer` | The history: New entries are added at the end of the file. |
| Errors of a `BackgroundService` | If Warden cannot monitor any pair, it ends with an error. Before .NET 11, the exit code was 0, as if everything was fine. |
| OpenAPI 3.2 | The API documentation |

---

## ⚙️ Configuration

Warden is driven by `appsettings.json` in its own folder, no matter in which folder it is started. Another folder can be set with `--contentRoot=<folder>` or the environment variable `DOTNET_CONTENTROOT`:

```json
"MonitorSettings": {
  "AlertCooldownMinutes": 10,
  "Smtp": {
    "Host": "localhost",
    "Port": 1025,
    "FromEmail": "warden@local",
    "ToEmail": "admin@local",
    "Security": "Auto"
  }
}
```

The pairs are not in this file. They are added in the [dashboard](#-dashboard) and saved in `data/pairs.json` next to `Warden.exe`. The dashboard asks for the same settings as described below. The file looks like this:

```json
{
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
      "HealthCheckIntervalSeconds": 5,
      "FailureThreshold": 3,
      "RecoveryThreshold": 2,
      "PendingTimeoutSeconds": 60,
      "AutomaticRecovery": true,
      "RecoveryDelaySeconds": 60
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
      "HealthCheckIntervalSeconds": 60,
      "FailureThreshold": 3,
      "RecoveryThreshold": 2
    }
  ]
}
```

- **From an earlier version:** If `data/pairs.json` does not exist yet, Warden takes over `MonitorPairs` from `appsettings.json` when it starts and saves them there. Afterwards, `MonitorPairs` in `appsettings.json` is ignored, and the log contains a warning until it is removed. The demo and the CI also use this to start with pairs.
- **Changes by hand:** `data/pairs.json` can be changed in an editor, but only while Warden is stopped. Otherwise, the next change in the dashboard replaces the file.

| `Type` | Required setting | What Warden does |
|--------|------------------|------------------|
| `WindowsService` | `ServiceName` | Checks, starts and stops the service |
| `Docker` | `ContainerName` | Checks, starts and stops the container |
| `Ping` | `HealthCheckUrl` | Only checks the URL |
| `None` | – | Nothing. Only allowed for the fallback. |

For `WindowsService` and `Docker`, a `HealthCheckUrl` is an optional additional check. Warden also runs on Linux, but `WindowsService` is only available on Windows.

**Warden checks the configuration when it starts.** If something is wrong, for example a misspelled setting, it does not start, and the log says what has to be corrected. This also applies to `data/pairs.json`. The dashboard checks every new pair in the same way. Each service and each container can only be used once in all pairs. Otherwise, a healthy pair could stop a fallback that another pair needs. A name must not be `*`, begin with `#`, begin or end with a space, or contain `/`, `\` or control characters, because `maintenance.txt` and the addresses of the API could not use it.

> ⚠️ **A URL with a password,** for example `https://user:password@host/health`, is saved in `data/pairs.json` as plain text. Make sure that the folder is protected (see [Who Can Open the Files of Warden?](#who-can-open-the-files-of-warden)).

| Setting (for all pairs) | Default | Meaning |
|-------------------------|---------|---------|
| `AlertCooldownMinutes` | `10` | Protects against a flood of emails. During this time, the first three alerts of the same kind are sent at once for each pair. Further ones are sent together in one email after this time ("REPEATED ALERTS"). Other alerts are still sent at once. With `0`, every alert is sent at once. The log always contains all alerts right away. |

| Setting (`Smtp`) | Default | Meaning |
|------------------|---------|---------|
| `Host`, `Port` | `localhost`, `1025` | Address of the mail server |
| `FromEmail`, `ToEmail` | `warden@local`, `admin@local` | Sender of all emails, and recipient of the pairs without own `EmailRecipients` |
| `Security` | `Auto` | Encryption: `StartTls` (usually port `587`) or `SslOnConnect` (usually port `465`). Both never send anything without encryption. `Auto` only encrypts if the server supports it, and always on port `465`. `None` never encrypts. |
| `CheckCertificateRevocation` | `true` | Also checks whether the certificate of the mail server has been revoked. Set it to `false` if the certificate authority has no revocation list. The certificate itself is always checked. |
| `Username`, `Password` | – | Login, if the mail server requires it (see [Email with Encryption and Login](#-email-with-encryption-and-login)) |

| Setting (per pair) | Default | Meaning |
|--------------------|---------|---------|
| `HealthCheckIntervalSeconds` | `5` | How often the pair is checked, in seconds (at least `1`). If a check takes longer, the next one follows at once. After Warden has started or stopped a service, it waits for the whole time, so the service can get ready. |
| `FailureThreshold` | `3` | Failed checks in a row before the fallback takes over. Until then, the pair is `Degraded` and nothing is switched. With `1`, the first failed check is enough. |
| `RecoveryThreshold` | `2` | Successful checks in a row in `Recovering` before the fallback is stopped and the pair is `Healthy` again |
| `PendingTimeoutSeconds` | `60` | How many seconds a target may be changing its status, for example while starting or stopping (at least `1`). After that, every check counts as failed. Use a higher value if a service needs longer to start, or if its Docker health check has a longer start period. |
| `AutomaticRecovery` | `true` | After a failover, Warden itself starts the main service again. Set it to `false` if both services cannot run at the same time (see [Failover and Recovery](#-failover-and-recovery)). |
| `RecoveryDelaySeconds` | `60` | Seconds between the failover and the first attempt to start the main service again (at least `1`). The pause doubles after each failure, up to 30 minutes. |
| `SendEmails` | `true` | Sends the alerts of this pair by email. With `false`, they are only written to the log. |
| `EmailRecipients` | `[]` | Who receives the alerts of this pair, at most 20 addresses. All of them get the same email. Empty: `Smtp:ToEmail`. |
| `EmailRecipientField` | `To` | `To`: every recipient sees the addresses of the others. `Bcc`: nobody does, and the email says `undisclosed-recipients` in To. It also applies to `Smtp:ToEmail`. |

A URL must answer within 5 seconds. With the defaults, the fallback takes over about 10 seconds after the first failed check, plus the time for stopping the main service. If the main service hangs, this takes about 15 seconds in total, because every check needs the full 5 seconds.

Errors during a check also count as failed checks, for example if a container is missing, or if Docker cannot be reached or does not answer within 10 seconds. Use a higher `FailureThreshold` for Docker pairs if a Docker restart should not cause a failover.

If a container has its own Docker health check (`HEALTHCHECK`), Warden uses its result: `unhealthy` is a failed check. If a `HealthCheckUrl` is configured as well, both checks must succeed. A container that Docker keeps restarting (`restarting`) also counts as failed.

---

## 📊 Dashboard

Warden shows its dashboard at the address of its API, by default [http://localhost:5000](http://localhost:5000). The pages update themselves as soon as something changes.

- **Overview:** All pairs with their state, how long they have been in it, the last result of both services and the time of the last check (see the picture at the top of this README). Above them, the number of pairs in each of the seven states. Below them, the states are explained, with a sketch of when a pair goes from one state to another.
- **Page of a pair:** Its state among all states, a timeline of its past, its settings, its emails and its last 50 changes with their reasons. A click anywhere on a card of the overview opens it.

  ![Page of a pair: Its fallback has been active for 18 minutes. The timeline shows the last 30 days with their outages. Below it are the services, the settings and the recipients of the emails.](images/dashboard-pair.png)

- **Timeline:** Bars of minutes (the last hour), hours (the last day), days (the last 30) or months (the last 12). Each bar has the color of the worst problem in its time, so even an outage of a few seconds is visible in a month. Its tooltip contains how long the pair was in each state. A click on a bar shows its time in smaller bars, for example the hours of a day. Above the bars, the share of `Healthy`, the number of outages and the time with problems are summed up. Maintenance does not count as a problem. The time in which Warden was stopped is gray, also after a crash.
- **Emails of a pair:** A switch turns them off, for example during planned work. Then, Warden only writes the alerts of this pair to the log, and its card says "Emails off". Own recipients replace `Smtp:ToEmail` for this pair. They are in To, so they see each other, or in Bcc, so nobody sees the others. A change takes effect at once, without a restart, also for emails that are still waiting for the mail server: they are not sent after the emails were turned off, and they go to a corrected address.
- **Adding a pair:** Warden checks it like all pairs when it starts, saves it and monitors it at once. The services must already exist.

  ![Form to add a pair, with a Windows service as the main service and a container as its fallback](images/dashboard-add-pair.png)

- **Removing a pair:** Warden first completes a running switch, which can take some minutes. If it is just returning to the main service (`Recovering`), it stops the main service again, like when Warden is stopped, so only the fallback keeps running. Afterwards, it neither starts nor stops the services any more. If the pair is added again later, it begins from the start, also for its alerts.
- **Health of Warden:** The header shows whether Warden itself works, like `/health`.

Everyone who can open the dashboard can see the pairs, like with the API. **Only a signed-in user can add and remove them and change their emails.** The addresses belong to people, so only a signed-in user sees them. Without a login in the settings, the dashboard only shows the pairs. To set up the login, run this as Administrator:

```powershell
.\scripts\warden.ps1 password -User admin
```

The script asks for the password twice (at least 12 characters), lets Warden create its hash and saves both in `appsettings.Production.json` next to `appsettings.json`. If it creates this file for the Windows service, it protects it like described in [Email with Encryption and Login](#-email-with-encryption-and-login). Warden uses the new login within a minute, without a restart. On Linux, create the hash with `Warden hash-password` and set the environment variables `Dashboard__Username` and `Dashboard__PasswordHash`.

| Setting (`Dashboard`) | Default | Meaning |
|-----------------------|---------|---------|
| `Username` | – | Name of the user who may change the pairs. Upper and lower case do not matter. |
| `PasswordHash` | – | Hash of the password, never the password itself. If it has the wrong format, Warden does not start. |

- **Sign-in:** It lasts 8 hours and is not extended. If the password is changed, it ends at once, also in a dashboard that is still open (within a minute). A Windows service keeps the sign-ins when it is restarted. In a container, they end when the container is created again, and the log warns about this at the start.
- **Failed attempts:** After 5 failed attempts in a row from the same address, further ones from there have to wait: 30 seconds, then twice as long each time, up to 15 minutes. Others can still sign in, so nobody can lock out the administrator. The log contains every failed attempt with its address and every change of a pair with the name of the user.
- **Network:** Without HTTPS, the password and the cookie of the sign-in are sent without encryption. Read [Security Considerations](#-security-considerations) before you make the dashboard available to others.

---

## 🔁 Failover and Recovery

| State | Meaning |
|-------|---------|
| `Startup` | Warden has just been started, and there is no result of a check yet, for example because the main service is still starting. In the history, it also marks the time in which Warden was stopped or the pair was removed. |
| `Healthy` | The main service does the work. The fallback is stopped. |
| `Degraded` | Checks have failed, but fewer than `FailureThreshold` in a row. Nothing has been switched yet. |
| `FallbackActive` | Warden has stopped the main service and started the fallback. |
| `MainDown` | Like `FallbackActive`, but for pairs without a fallback (`None`): The main service has failed, and nothing replaces it. |
| `Recovering` | The main service has been started again, but has to prove that it is stable. Until then, the fallback keeps running. |
| `Maintenance` | Warden only checks both services, but neither starts nor stops them (see [Maintenance](#-maintenance)). |

![When a pair goes from one state to another, and what Warden does then](images/states.png)

After a restart of Warden, an outage or a maintenance goes on (see [History and Restart](#-history-and-restart)).

**How Warden returns to the main service:**

1. After the failover, Warden waits for `RecoveryDelaySeconds` and then starts the main service. If it is still running but hangs, Warden stops it first.
2. The pair is now `Recovering`. Before the first successful check, the attempt only fails after `FailureThreshold` failed checks in a row, so the main service has time to start. After the first successful check, a single failed check is enough.
3. After `RecoveryThreshold` successful checks in a row, Warden stops the fallback, and the pair is `Healthy` again.
4. If the attempt fails, Warden stops the main service again and sends "RECOVERY FAILED". Further failed attempts in the same outage are only logged.

- **Growing pauses:** After each failure, the pause doubles, up to 30 minutes. The pauses only start from the beginning once the pair has been healthy for 30 minutes. A service that keeps crashing is therefore not restarted all the time.
- **No working fallback:** If the fallback has failed, or if Warden cannot start it (`Ping`, `None`), the pauses only grow from 5 seconds to 1 minute. With `None`, Warden simply restarts a failed service.
- **`Ping` as main:** Warden cannot start it, but returns to it once the URL is available again.
- **Dependent Windows services:** When Warden stops a service, Windows also stops all services that depend on it. Once the service is stable again, Warden starts those that were running before. If one of them cannot be started, the email "SERVICE RECOVERED" names it. Warden forgets them when it is restarted, but the log contains their names.

> ⚠️ **Both services run at the same time during a recovery.** If that is not possible, for example because both use the same port or would process the same data twice, set `AutomaticRecovery` to `false`. Warden then never starts the main service. Otherwise, a broken main service can take the port of a fallback that is still starting. In the worst case, none of them works until you restart the fallback by hand. To switch back to the main service by hand, turn on the [maintenance mode](#-maintenance), stop the fallback, start the main service, and turn the maintenance mode off again. If both services can run at the same time, it is enough to start the main service. Warden notices this and stops the fallback.

> ⚠️ **Maintenance:** Turn on the [maintenance mode](#-maintenance) before you stop a main service on purpose. Otherwise, Warden starts the fallback, and with automatic recovery also the main service.

---

## 🔧 Maintenance

Use the maintenance mode when you work on a service, for example for an update. Warden still checks both services of the pair, and the API shows their health, but Warden neither starts nor stops them. **There is no failover during this time.**

1. Create the text file `maintenance.txt` in the folder of `Warden.exe`. It contains one pair name per line:

   ```text
   # Update of the order service
   OrderService
   ```

   `*` stands for all pairs. Upper and lower case do not matter. Lines that begin with `#` are comments.
2. **Wait for the email "MAINTENANCE"** or until the API shows the state `Maintenance`. Warden reads the file before every check.
3. Do your work. At the end, make sure that the main service is running and the fallback is stopped.
4. Remove the line or delete the file. Warden sends "MAINTENANCE" again and begins from the start (`Startup`). If both services are running, it stops the fallback. If the main service is not healthy, it starts the fallback and reports this as a new outage.

- **During a recovery:** If Warden has just started the main service again (`Recovering`), it first stops it again, so only the fallback keeps running.
- **Reminder:** Warden sends "MAINTENANCE" again every 24 hours, so nobody forgets to end the maintenance.
- **Restart:** Warden also reads the file after a restart of the server or of Warden. If the maintenance is still active, there is only a second email after a break of more than one hour.
- **Saving the file:** A change only counts if it lasts for 2 seconds. While a file is being saved, it can be empty or missing for a moment.
- **Typing mistakes:** If there is no email, check the name. The log contains a warning for every unknown name.
- **Unreadable file:** If Warden cannot read `maintenance.txt`, nothing changes, and the log contains an error. After a restart, all pairs are then in maintenance mode, because someone is probably working on a service.
- **Permissions:** Whoever can change files in the folder of `Warden.exe` can also turn off the failover. Only administrators should be able to do this.

---

## 🕘 History and Restart

Warden saves its data in the folder `data` next to `Warden.exe`:

| File | Content |
|------|---------|
| `pairs.json` | All pairs with their settings. A change in the dashboard is saved at once, before it takes effect. |
| `history.jsonl` | Every change of a pair's state with its time and reason, one per line. Warden needs the last 1000 changes of each pair. The [API](#-rest-api) returns them, and the timeline of the dashboard is made of them. Older ones are removed from time to time. |
| `checkpoint.json` | The current state of all pairs and all emails that have not been sent yet |
| `checkpoint.new.json` | If this file exists, it contains the newest state. Normally, it replaces `checkpoint.json` at once. On Windows, this is not possible while another program is reading `checkpoint.json`, for example a backup. |

**Time without monitoring:** When Warden is stopped or a pair is removed, the history gets a change to `Startup` ("Warden has been stopped."). After a crash, this change is added after the restart, with the time at which Warden last saved its state, at most a minute before the crash. Every change therefore begins with the state at the end of the one before, and the timeline does not show a state for a time in which nobody checked the pair.

**After a restart, Warden continues where it was before:**

- **Outage:** The pair stays in `FallbackActive` or `MainDown`, and the API still shows since when. There is no second "MAIN SERVICE CRASHED", but "SERVICE RECOVERED" follows as usual. A recovery that was not completed is repeated.
- **Repeated failover:** Both services may have changed in the meantime. For example, a restart of the server may have started both of them, and the broken main service now uses the port of the fallback. If the main service still fails `FailureThreshold` checks in a row, Warden therefore stops it and then starts the fallback, but not earlier. A fallback that is already running may be in use. If it is unhealthy, it only gets a fresh start after `FailureThreshold` failed checks in a row, or if "FALLBACK FAILED" has already been sent. You already know about the outage, so the repeated failover is only logged. Then, everything goes on as after any failover.
- **Maintenance:** It goes on without a second email. The reminder still comes every 24 hours.
- **No outage and no maintenance:** The pair begins with `Startup`, and the first checks decide.
- **Unsent emails:** Warden sends them after the restart, unless they are older than 24 hours. This also applies to pairs that were renamed or removed in the settings.
- **Replaced services:** If you configure another service or container for a pair, its outage goes on, but Warden reports all problems of the new one.

This also works after a crash or a power failure. Warden saves its state within a second after each check. Before it sends an email, it also saves the email and the current state. After a crash, it may therefore send an email twice, but it does not continue an outage that you consider to be over. This only becomes possible if Warden can neither save nor delete its state, or if the disk does not answer. In both cases, the log says what you have to do.

- **Break of more than one hour:** Warden does not know what has happened in the meantime. For example, a service may have been repaired and then failed again. It therefore begins with `Startup` and reports every problem again. If an outage is already over by then, there is no "SERVICE RECOVERED".
- **Full disk or missing permissions:** Warden still monitors all pairs and keeps trying to save its data. The log contains an error until this works again. Emails are delayed by up to 10 seconds. Before Warden sends them, it deletes the old state, because this could hide a new outage. If Warden is restarted before it can save its data again, it may repeat some alerts, and unsent emails may be lost. If the old state cannot be deleted either, or if the disk does not answer within these 10 seconds, the email is sent nevertheless.
- **Blocked file when Warden starts:** If another program does not allow Warden to read its state, for example a virus scanner, Warden tries again for about 4 seconds. After that, it begins from the start, and unsent emails are lost. The log still contains all alerts.
- **Damaged files:** If the saved state is damaged, Warden begins from the start and may repeat some alerts. The file may contain unsent emails, so it is kept as `checkpoint.damaged.json`. In the history, only the damaged lines are left out.
- **Update:** Keep the folder `data` when you install a new version of Warden. Otherwise, Warden forgets all pairs.
- **Start from the beginning:** Stop Warden and delete all files in the folder `data` that begin with `checkpoint`. They may contain unsent emails.
- **Permissions:** The account that runs Warden needs write access to the folder `data`. Apart from it, only administrators should be able to open these files. Otherwise, someone could decide which services Warden starts and stops, hide an outage or send emails in Warden's name. [Who Can Open the Files of Warden?](#who-can-open-the-files-of-warden) describes how the folder is protected.

---

## 📧 Email with Encryption and Login

The default settings are made for a local test server. For a real mail server, use `StartTls` or `SslOnConnect`. With `Auto`, an attacker in the network could prevent the encryption. `Auto` is therefore only suitable for a server on the same computer or in a trusted network.

- **Check without an email:** When Warden starts and then once a day, it connects to the mail server and logs in, but sends no email. If this fails, the log and `/health` name the reason. Warden still monitors all pairs and repeats the check, with pauses that grow from 5 minutes to 1 hour. Only a real email can show whether the mail server accepts the sender and the recipient.
- **Certificate:** The computer must trust the certificate of the mail server. Otherwise, Warden sends nothing, and the log names the reason. If your company has its own certificate authority, install its root certificate. If this authority has no revocation list, also set `CheckCertificateRevocation` to `false`. Without this, the connection fails, because Warden cannot check whether the certificate has been revoked.
- **Password:** Warden never sends it without encryption, not even with `Auto`. Servers that only accept OAuth are not supported.
- **Failed login:** Warden does not repeat it at once, because too many failed logins could lock the account.
- **Mail server is down:** Warden keeps the alerts and tries to send them again for 24 hours, with pauses that grow from 1 to 15 minutes. A new alert causes an attempt at once. The emails arrive in the right order, and each one contains the time of its alert. They are also kept during a restart of Warden (see [History and Restart](#-history-and-restart)). The log always contains all alerts.
- **Rejected email:** If the mail server finally rejects an email, for example as spam, Warden does not send it again. Otherwise, it would block all further alerts.
- **Rejected address:** If the mail server finally rejects one of several recipients of a pair, for example a misspelled one, the others still get the email, and the log names the wrong address. If it rejects all of them, Warden keeps trying like when the mail server is down, and `/health` names the reason. As soon as the address is corrected in the dashboard, Warden tries again with it. A temporary answer (4xx), for example because of greylisting, delays the whole email, so every recipient gets it later.

**The password must not be in `appsettings.json`,** because that file is in the repository. Use one of these places instead:

- **Windows service:** Create the file `appsettings.Production.json` next to `Warden.exe`. It is loaded in addition to `appsettings.json`:

  ```json
  {
    "MonitorSettings": {
      "Smtp": {
        "Username": "warden",
        "Password": "<password>"
      }
    }
  }
  ```

  Then make sure that only administrators and the service can read it (run as Administrator). If the service uses a different account than `LocalSystem`, this account needs read access as well.

  ```powershell
  icacls "C:\Program Files\Warden\appsettings.Production.json" /inheritance:r /grant "*S-1-5-32-544:F" "*S-1-5-18:R"
  ```

  Do not use environment variables for a Windows service. They are saved in the registry, where every user of the computer can read them.
- **Linux:** Use the environment variable `MonitorSettings__Smtp__Password`, for example from a protected `EnvironmentFile` of systemd.
- **Development:** `dotnet user-secrets set "MonitorSettings:Smtp:Password" "<password>" --project src/Warden`

---

## 📝 Logs

Warden writes its log to the console and to the folder `logs` next to `Warden.exe`, also when it runs as a Windows service. A new file starts every day and after 20 MB. The last 31 files are kept.

The log contains every change of a pair's state with its reason. Health checks are only logged when their result changes, for example `Service OrderService.Main: Stopped`. A lasting problem is repeated once per hour. The log therefore stays readable, even during a long outage.

The section `Serilog` in `appsettings.json` contains all settings:

- **Level:** `MinimumLevel`, for example `Debug` as `Default`. `Override` changes the level of single categories, for example `"Override": { "Warden": "Debug" }`. To keep the log readable, only warnings are logged for web requests and health checks by default.
- **Other folder:** Change `path`, for example to `D:/Logs/warden-.log`. The date is added before `.log`. `%WARDEN_FOLDER%` stands for the folder of `Warden.exe`. Do not use relative paths, because they start in `C:\Windows\System32` for a Windows service.
- The account that runs Warden needs write access to the folder. Otherwise, there are no log files.

If Warden runs as a Windows service, warnings and errors are also in the Windows event log (Event Viewer → Windows Logs → Application, source `.NET Runtime`). This works even if the log files cannot be written.

---

## 🐳 Local Development (Mailpit)

Warden ships with a `docker-compose.yml` that starts **Mailpit** – a local SMTP test server that captures outgoing emails without sending them.

```bash
# Start Mailpit (run from repo root)
docker compose up -d
```

| Port | Purpose |
|------|---------|
| `1025` | SMTP (configure in `appsettings.json`) |
| `8025` | Web UI – view captured emails at [http://localhost:8025](http://localhost:8025) |

The default `appsettings.json` already points to `localhost:1025`, so no changes are needed for local testing.

Earlier versions of Warden used MailHog on the same ports. If it is still running, remove it with `docker compose up -d --remove-orphans`.

---

## 📦 Deployment (Windows Service)

The server needs the .NET 11 and ASP.NET Core 11 runtimes. `dotnet --list-runtimes` must show `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` with version **11.0.0 or later**. Do not use a preview version, because some of them contain a library with known vulnerabilities (`System.Security.Cryptography.Pkcs`).

On x64 servers, .NET 11 needs a processor with the [x86-64-v2 instructions](https://learn.microsoft.com/en-us/dotnet/core/compatibility/jit/11/minimum-hardware-requirements). Otherwise, Warden does not start. In a virtual machine, they may be missing because of its configured processor type.

Quick start (run as Administrator):

```powershell
# 1. Publish
dotnet publish ./src/Warden/Warden.csproj -c Release -r win-x64 --self-contained false -o "C:\Program Files\Warden"

# 2. Install. The path contains a space, so it must be in quotes inside the single quotes.
New-Service -Name "WardenMonitor" -BinaryPathName '"C:\Program Files\Warden\Warden.exe"' -DisplayName "Warden Monitor Service" -StartupType Automatic

# 3. Protect the folder "data", start the service and set up the login of the dashboard. Then add the pairs at http://localhost:5000
.\scripts\warden.ps1 start
```

> ⚠️ **Only administrators may change files in this folder.** The service has full access to the computer (`LocalSystem`). Whoever can replace `Warden.exe` gets the same access, and whoever can change the settings decides which services Warden starts and stops. `C:\Program Files` is protected by default. A new folder directly on `C:\`, for example `C:\Warden`, is not: By default, every signed-in user can change files there.

If Warden is stopped while it is switching between the main service and the fallback, it first completes the switch. If it is returning to the main service at this moment (`Recovering`), it stops the main service again, so only the fallback keeps running. After its next start, it tries the return again. Finally, Warden sends all alerts that it has not sent yet, but waits no longer than 30 seconds for the mail server. It sends the remaining ones after its next start. Together, this can take up to 4 minutes, so do not end the process by force. When Windows shuts down, it may end Warden earlier. In this case, Warden continues from its last saved state (see [History and Restart](#-history-and-restart)). It also checks both services. If the main service is healthy, it stops the fallback. Otherwise, it stops the main service and makes sure that the fallback is running.

### Start, Stop and Monitor with a Script

`scripts/warden.ps1` saves the manual steps of daily operation on Windows. It controls the Windows service `WardenMonitor`. Without this service, it starts `Warden.exe` as a process in the background, from `C:\Program Files\Warden` or from the folder in `-Folder`. If Warden is not installed at all, for example on a computer for development, the script builds the version of the repository into `artifacts\warden` and starts it from there. It builds it again when the source code has changed. Pairs are added and removed in the [dashboard](#-dashboard).

```powershell
.\scripts\warden.ps1                                     # Starts Warden with its dashboard, like start
.\scripts\warden.ps1 status                              # Is Warden running and working, and in which state is every pair?
.\scripts\warden.ps1 watch -Interval 10                  # Shows the status again and again and lists every change of a state
.\scripts\warden.ps1 start                               # Starts Warden and waits until it answers. If it is already running, shows the status.
.\scripts\warden.ps1 stop                                # Stops Warden properly, which can take up to 4 minutes
.\scripts\warden.ps1 restart
.\scripts\warden.ps1 history -Pair OrderService          # The last changes of a pair's state
.\scripts\warden.ps1 logs -Follow                        # The end of the newest log file, then every new line
.\scripts\warden.ps1 maintenance -Pair OrderService -On  # Turns on the maintenance mode and waits until Warden shows it
.\scripts\warden.ps1 maintenance -Pair OrderService -Off
.\scripts\warden.ps1 password -User admin                # Sets up the login of the dashboard
.\scripts\warden.ps1 protect                             # Only administrators and Warden can open the folder data
```

- Starting and stopping the Windows service and changing `maintenance.txt` in `C:\Program Files\Warden` usually need a PowerShell that runs as administrator.
- If PowerShell does not run scripts, use `powershell -ExecutionPolicy Bypass -File .\scripts\warden.ps1 status`.
- Without a command, the script starts Warden. The monitoring and the dashboard always run together in the same process, so there is nothing else to start. If the dashboard has no login yet, the script then asks for one.
- For the Windows service, `start`, `restart` and `password` also protect the folder `data` if it still has the rights of the folder above it. Rights that you have set yourself are not changed.
- The script reads the address of the API from the setting `Urls` in `appsettings.json`, otherwise it uses `http://localhost:5000`. `-Url` sets another one. `start` and `status` also show the address of the dashboard.
- If Warden runs as a process, the script stops it with Ctrl+Break. Warden then completes a running switch and sends its last emails, like when a Windows service is stopped. The script never ends Warden by force, and it never starts or stops the monitored services.
- If Warden does not start, for example because of a wrong setting, the script shows the reason from the log.
- `Get-Help .\scripts\warden.ps1 -Full` describes all options.

---

## 🌐 REST API

By default, the API is available at `http://localhost:5000`, next to the [dashboard](#-dashboard). Another address can be set in `appsettings.json`, for example `"Urls": "http://localhost:5080"`. Read [Security Considerations](#-security-considerations) before you make it available in the network. Upper and lower case of `{name}` do not matter.

| Method | Route | Description |
|--------|-------|-------------|
| `GET` | `/api/v1/pairs` | All monitored pairs with current state |
| `GET` | `/api/v1/pairs/{name}` | Single pair by name – `404` if not found |
| `GET` | `/api/v1/pairs/{name}/history` | Last state changes of a pair, beginning with the newest one – `404` if not found. `?limit=` sets how many are returned (`1` to `1000`, `100` by default). |
| `GET` | `/health/live` | `200` as long as Warden answers |
| `GET` | `/health/ready` | `200` if Warden monitors all pairs, otherwise `503` with the reason |
| `GET` | `/health` | Like `/health/ready`, but also shows why no emails can be sent |
| `GET` | `/scalar/v1` | Interactive API documentation (Scalar UI), only in development |
| `GET` | `/openapi/v1.json` | Raw OpenAPI 3.2 schema, only in development |

Development means that the environment variable `DOTNET_ENVIRONMENT` is `Development`. `dotnet run` sets it automatically.

Example response:

```json
[
  {
    "pairName": "OrderService",
    "state": "Healthy",
    "stateChangedAt": "2026-11-29T18:30:05.1234567+00:00",
    "lastMainHealth": "Running",
    "lastFallbackHealth": "Stopped",
    "lastCheckedAt": "2026-11-29T19:02:10.7654321+00:00"
  }
]
```

- All times are in UTC. `lastCheckedAt` shows whether the values are up to date. During a failover or a recovery, it can be a few minutes old.
- Before the first check, both health values and `lastCheckedAt` are `null`. Without a fallback (`None`), `lastFallbackHealth` is always `null`.

Example response of the history:

```json
[
  {
    "time": "2026-11-29T18:30:05.1234567+00:00",
    "from": "Degraded",
    "to": "FallbackActive",
    "reason": "The main service failed 3 checks in a row (status: Crashed)."
  }
]
```

`/health` and `/health/ready` only show whether Warden itself works. A service that is down is not an error of Warden, so it does not change the result:

```json
{
  "status": "Unhealthy",
  "problem": "Pair 'OrderService' is not monitored, see the log."
}
```

- `Unhealthy` (`503`): A pair is not monitored, or its last check is too old (two intervals plus 5 minutes, because Warden does not check while it starts and stops services). Use this for an alert in your monitoring system.
- `Degraded` (`200`): No pairs are configured, or no emails can be sent. Email problems are only shown in `/health`. Warden still monitors all pairs, so your monitoring system has to check `status` and not only the status code to notice them.
- Failed requests to `/health` are not logged, because they would be repeated all the time. The log contains the reason why a pair is not monitored.

---

## 🔒 Security Considerations

- **API Access:** The REST API is strictly read-only (no POST/PUT endpoints to stop services). It has no login and no encryption. By default, it can only be reached from the same computer (`localhost`).
- **Dashboard:** It shows the same as the API. Only a signed-in user can add and remove pairs, and every change checks the sign-in again. The cookie of the sign-in cannot be read by scripts and is not sent with requests from other websites (`SameSite=Strict`). Forms of other websites are rejected, because they do not know the token of the page (antiforgery). After the sign-in, Warden only leads to its own pages.
- **Access from the network:** The API shows the names, the states and the history of all pairs. The reasons can contain error messages, for example if a service could not be started. The same applies to the files in the folder `data`, which also contain unsent emails and, in `pairs.json`, the URLs of the health checks. The dashboard and the API never show these URLs. Before you make it available to others, put a reverse proxy with HTTPS and a login in front of it, for example IIS or nginx. This also protects the password of the dashboard. Keep Warden itself on `localhost`, so nobody can bypass the proxy. The proxy has to pass on WebSockets, because the dashboard uses them, and the headers `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`. Warden only trusts them from a proxy on the same computer. Then, the cookie of the sign-in is only sent over HTTPS, and redirects lead to the address of the proxy.
- **Docker Socket:** Warden accesses the local Docker, through the `docker_engine` pipe on Windows and `/var/run/docker.sock` on Linux. Therefore, the service requires Administrator/root privileges. This is by design, as Warden acts as a local host orchestrator.

### Who Can Open the Files of Warden?

The files in the folder `data` are plain text. They contain the pairs with their URLs, the recipients of the emails and the emails that have not been sent yet, and they decide which services Warden starts and stops. **Only administrators and the account that runs Warden can therefore open this folder:**

- **Windows:** `scripts/warden.ps1` protects the folder when it starts the service or sets up the login. For an existing installation, or without the service, run this as Administrator:

  ```powershell
  .\scripts\warden.ps1 protect
  ```

  Without this protection, every user of the computer can read the files in `C:\Program Files`, and in a new folder directly on `C:\`, every signed-in user can even change them.
- **Linux:** Warden creates the folder with the mode `700`, so only its own account and `root` can open it. An existing folder keeps its mode.
- **Check at every start:** If every user of the computer can still read or change the files, Warden writes a warning with the right command to the log. It never changes the rights on Windows itself and starts in any case, because the monitoring is more important.

**Who is an administrator?** Warden has no list of its own. Windows decides this: everyone in the local group `Administrators`, in a domain also its administrators. They need a program that runs as administrator to open the files. This shows and extends the group (run as Administrator):

```powershell
Get-LocalGroupMember -SID S-1-5-32-544
Add-LocalGroupMember -SID S-1-5-32-544 -Member "SERVER\anna"
```

Administrators can do everything on the computer, so do not add someone only because of Warden. For this, a group of your own is better. Its members can read the files, but not change them:

```powershell
New-LocalGroup -Name "Warden Readers"
Add-LocalGroupMember -Group "Warden Readers" -Member "SERVER\anna"
icacls "C:\Program Files\Warden\data" /grant "Warden Readers:(OI)(CI)RX"
```

`warden.ps1` keeps such a group, and Warden does not warn about it. New members have to sign in to Windows again.

- **Not the same as the login of the dashboard:** Nobody needs access to these files to add or remove pairs. The [dashboard](#-dashboard) has its own username and password, which have nothing to do with the accounts of Windows.
- **Not included:** The folder `logs` keeps its rights. It contains the names and the states of the pairs, error messages, the addresses of failed sign-ins and email addresses that the mail server has rejected. `appsettings.json` contains `ToEmail`. Passwords belong into `appsettings.Production.json`, with the rights described in [Email with Encryption and Login](#-email-with-encryption-and-login).

---

## 🔍 Troubleshooting

### Warden does not start

- If the configuration is wrong, the log contains all mistakes, for example `Pair 'OrderService', Main: ServiceName is missing.`
- For misspelled settings and unreadable values (e.g. `"5s"` instead of `5`), the setting is named in the first lines of the error
- If `data/pairs.json` contains a mistake or cannot be read, the log names it. Correct the file while Warden is stopped, or restore it from a backup.

### Warden starts but no health checks run

- Open the dashboard. If there are no pairs, it says so, and the log contains a warning.
- Verify the configured `ServiceName` / container name exists on the host
- Open `/health`. It names all pairs that are not monitored.
- Check logs for `"Starting monitoring loop for pair: {PairName}"` – if missing, the pair was not initialized

### Cannot sign in to the dashboard

- "No login is set up": Run `.\scripts\warden.ps1 password` as Administrator.
- "Too many failed attempts": Wait for the time that the page shows. Each further failed attempt doubles it, up to 15 minutes.
- After a change of the password, every user has to sign in again.
- If `appsettings.Production.json` has been changed to something invalid, nobody can sign in, and the log names the mistake.

### Container stays in "stopping" state

- A container may take as long to stop as its own stop timeout allows (`--stop-timeout`, or `stop_grace_period` in Docker Compose). Warden waits for that time plus 30 seconds, or 60 seconds in total if the container has no stop timeout of its own.
- If Docker still has not answered by then (e.g. daemon crash), Warden logs the error and starts the fallback anyway
- Check Docker daemon health: `docker info`

### Emails are not arriving

- Open `/health`. If Warden could not use the mail server the last time, it names the reason.
- Open the page of the pair. Its emails may be turned off, or they may go to its own recipients instead of `Smtp:ToEmail`. If the mail server has rejected an address, the log names it.
- Confirm Mailpit is running: `docker ps` – look for `warden-mailpit`
- Open [http://localhost:8025](http://localhost:8025) to see captured messages
- For production SMTP, check firewall rules on port 25/587/465 and the settings for [encryption and login](#-email-with-encryption-and-login)
- If the log contains `SslHandshakeException`, the computer does not trust the certificate of the mail server, or `Security` does not match the port
- Check Warden logs for `"Background email send failed"` – this means all 3 Polly retries failed. The entry contains the reason and what Warden does next.

### State machine stuck in FallbackActive

- The main service could not be started, or it was not healthy afterwards. The reason is in the email "RECOVERY FAILED" and in the log.
- If `AutomaticRecovery` is `false`, switch back by hand (see [Failover and Recovery](#-failover-and-recovery))
- There can be up to 30 minutes between two attempts. If you have solved the problem, you can start the main service by hand at any time. Warden notices this with the next check.
- Inspect `GET /api/v1/pairs/{name}` – `lastMainHealth` will show the current health reading

### Email "FALLBACK FAILED"

- The fallback could not be started, or several checks in a row failed (`FailureThreshold`). The service may be unavailable.
- Warden keeps trying to start the fallback: with the next check, then with pauses that grow from 5 seconds to 1 minute
- If the fallback was stable and then hangs (it is running, but its health check fails), Warden restarts it once. If that does not help, the cause is probably elsewhere, for example a database. Check it manually.
- A fallback that has never been stable is not restarted, because it may only need more time to start
- As long as no fallback is working, Warden also tries to start the main service more often (unless `AutomaticRecovery` is `false`)
- Once the fallback is stable again (`RecoveryThreshold`), Warden sends "FALLBACK RECOVERED"

### Email "FALLBACK STOPPED" or "FALLBACK NOT STOPPED"

- While the main service is healthy, the fallback must not run, because both could do the same work (for example, process the same order twice)
- Once the main service is stable (`RecoveryThreshold`), Warden stops a running fallback and sends "FALLBACK STOPPED". This also applies if someone started it by hand.
- If the check of the fallback fails, it may still be running. Warden then tries to stop it as well, but only writes this to the log.
- If the fallback cannot be stopped, Warden sends "FALLBACK NOT STOPPED" and keeps trying, with pauses that grow from 5 seconds to 1 minute
- If the email or the log says that a Windows service "did not stay stopped", something else has probably started it again, for example a script or another program
- Warden never stops targets of type `Ping` or `None`

### Log entry "The history or the current state cannot be saved"

- The entry contains the reason. Usually, the disk is full, the account that runs Warden has no write access to the folder `data` next to `Warden.exe`, or another program is using the file.
- Warden still monitors all pairs and tries to save its data again every second. Another entry shows when this works again.
- If Warden is restarted before that, it may repeat some alerts, and unsent emails may be lost (see [History and Restart](#-history-and-restart)).
- If there is also an entry that begins with "The state can neither be saved nor deleted" or "An email for pair ... is sent, although", an old state could hide a new outage after a restart. If you have to restart Warden before the problem is solved, stop it, delete all files in the folder `data` that begin with `checkpoint`, and start it again.
- The warning "Old entries cannot be removed from the history" is less important: All changes are still saved, and Warden tries again after the next one.

### Log entry "Every user of this computer can read (or change) the files in ..."

- The folder `data` is not protected. Run the command from the log entry. The warning is gone after the next start.
- [Who Can Open the Files of Warden?](#who-can-open-the-files-of-warden) describes who has access then, and how to give it to others.

### Windows Service fails to start

- Run `sc.exe query "WardenMonitor"` to check status
- Check Windows Event Viewer → Windows Logs → Application for .NET runtime errors
- Ensure the .NET 11 and ASP.NET Core 11 runtimes are installed: `dotnet --list-runtimes` (`dotnet --version` only shows the SDK)
- Verify the `binPath` in the service registration points to the correct `.exe`

---

## 📐 Architectural Decisions

```text
src/Warden
├── Program.cs           Starts Warden. Every line of its setup is one topic.
├── Setup                Registers the services by topic (logging and the dashboard do it in their own folders)
├── Domain               Rules of a pair
│   ├── Monitoring       What Warden needs to know about a service
│   └── StateMachine     Decides and performs the switches (Enums, Records with the events and alerts)
├── Application          Monitoring, alerts, settings, login, history and restart
├── Infrastructure       Windows services, Docker, URLs, files, log and mail server
└── Api
    ├── Contracts, Controllers, HealthChecks
    └── Dashboard        Pages, Components, Layout, ViewModels, Models, Formatting, Authentication
tests
├── Warden.Tests               Unit tests and tests of the dashboard pages
├── Warden.IntegrationTests    The whole application in memory
└── Warden.ArchitectureTests   Rules for the layers and the clock
```

**Four layers, checked by tests**
- `Domain` contains the state machine, and `Application` the monitoring, the alerts and the settings. `Infrastructure` accesses Windows services, Docker, URLs, files and the mail server, and `Api` contains the endpoints. Only `Program.cs` and the folder `Setup`, which registers the services, know all of them.
- All layers are in the same project, so the compiler does not enforce this. The tests in `tests/Warden.ArchitectureTests` do it with [ArchUnitNET](https://github.com/TNG/ArchUnitNET). For example, the only library that `Domain` may use is `Stateless`, and only `Infrastructure` may access files and the network.
- `Setup` may use every layer, so a test makes sure that it only contains static classes. Everything else belongs to a layer.
- Every type has its own file, except for private helpers, and the subfolders show its kind, for example `Records` or `Interfaces`. The namespaces only name the topic. One namespace for each subfolder would create cycles between them, and a test forbids those.

**Stateless over a custom state machine**
- Invalid transitions (e.g. `HealthCheckOk` in the `Startup` state) throw an exception, so a bug in Warden cannot change the state unnoticed
- `OnEntryAsync` and `OnEntryFromAsync` are built in. For example, the failover starts exactly when the pair enters `FallbackActive`. A custom implementation would need its own checks for this.
- `CanFire()` shows whether a trigger is allowed in the current state, without manual state tables. For example, a successful check means nothing in `Healthy`, so Warden does not fire `HealthCheckOk` there.

**The state machine decides, other classes act**
- `PairStateMachine` only contains the states, their transitions and when a pair changes its state. `ServiceSwitcher` performs the failover and the return to the main service.
- `MainServiceController` and `FallbackController` each take care of one of the two services: they count its checks and know when the next attempt to start it is due. `PairReporter` reports what happens and catches the errors of all operations, so the next step of a switch still runs.

**MailKit over `System.Net.Mail.SmtpClient`**
- Microsoft [does not recommend](https://learn.microsoft.com/en-us/dotnet/api/system.net.mail.smtpclient#remarks) `SmtpClient` for new development, because it does not support many modern protocols. It suggests MailKit or other libraries instead.
- `SmtpClient` cannot encrypt the connection from the start (`SslOnConnect`, usually port 465). MailKit supports this and `StartTls`.
- With `Auto`, a local Mailpit still works without any TLS configuration.

**Domain events over direct dependency**
- `PairStateMachine` has no knowledge of `IEmailNotifier` – it only raises events such as `MainServiceCrashed`
- All events belong to a closed hierarchy (`closed`, new in C# 15). Their `switch` expressions need no default case, so the compiler warns if a new event is not handled. In the CI, this is an error.
- `PairRunner` handles these events. It logs them and passes the alerts on to `PairAlerts`, which sends them → SRP maintained

**A union for the types of targets**
- `MonitorTargetConfig` is made for `appsettings.json`. It has the settings of all types, so most of them are empty.
- `ToDefinition()` turns it into a `TargetDefinition` (`union`, new in C# 15). This is a Windows service, a container, a URL or no target, and it only has the settings of this type.
- These types have nothing in common that would need a base class. A union connects them without one.
- If a new type is added, the compiler warns that `MonitorTargetFactory` does not handle it yet. In the CI, this is an error.

**A dashboard in the same process**
- Blazor with interactive server rendering: The pages run in Warden and only send changes to the browser. They read the same objects as the API, so there is no second copy of the state.
- The runners notify a `StatusFeed` after every check and every change of a state. Notifying never waits, so a slow browser cannot delay a failover. The pages also update themselves every second, so times like "3 s ago" stay current.
- The first answer already contains all pairs (prerendering), so the page shows them before the connection to the browser is open.
- The whole dashboard is interactive, also the title in the head, because a page and the title that it sets need the same render mode. Only the sign-in is static, because only a normal request can set its cookie.

**View models only where a page has logic**
- The timeline, the emails of a pair, and adding and removing a pair each have a view model with their state and their logic. Their Razor files contain the markup. Blazor renders a component again after each of its events, so `INotifyPropertyChanged` is not needed.
- Everything that only shows values has no view model, for example a card of the overview. An additional class would only pass the values on.

**Pairs in their own file**
- The dashboard has to change the list of pairs. `appsettings.json` belongs to the administrators, so Warden does not rewrite it. The pairs are in `data/pairs.json`, in the format of `MonitorPairs`.
- A change is saved before it takes effect. If this fails, nothing changes. A removal completes a running switch before the monitoring ends, and further changes wait until then. Two runners therefore never control the same service.
- A pair that is removed and added again keeps its alerts. Otherwise, its emails that are still being sent would be saved twice.

**Rights of the folder instead of encryption or a database**
- Warden starts without a person, so a key would have to be on the same computer. Whoever could change the encrypted files as an administrator could also read the key or replace `Warden.exe`. For all others, the rights of the folder are enough.
- The files stay readable. In an emergency, an administrator can correct them in an editor, restore them from a backup or move them to another server.
- A database file such as SQLite would have the same rights as the JSON files, so it would not be safer. A database server needs a password of its own, and the monitoring would depend on another service that can fail.
- What the rights do not protect: a copy of the files, for example in a backup. Encrypt the backup or the drive for this.

**A login without a user database**
- There is one login in the settings: a username and a PBKDF2 hash of the password with a random salt and 600,000 iterations, the recommendation of OWASP. The password itself is never saved.
- The cookie contains a fingerprint of the hash. If the password changes, all sign-ins end, also in open dashboards, which check the sign-in every minute.

**One runner for each pair**
- `PairRunner` checks one pair at regular intervals and brings its services into a safe state when Warden is stopped. `PairRunnerFactory` creates everything that it needs.
- `PairSupervisor` starts a runner for every pair, also for pairs that are added later, and reports if a pair cannot be monitored. An error in one pair therefore does not affect the others.

**Regular checks with a replaceable clock**
- `PeriodicTimer` starts the checks at regular intervals, no matter how long each one takes. With a pause after each check, the failover for a service that hangs would take 25 seconds instead of 15.
- After Warden has started or stopped something, it creates a new timer. Otherwise, the next check could follow at once, and a service that has just been started would look as if it had failed.
- All time limits and pauses use `TimeProvider`, including the retries of Polly. The tests replace it with a fake clock and check exact times.
- An architecture test reads the metadata of `Warden.dll` and fails if any code uses the real clock, for example `DateTime.UtcNow` or `Task.Delay` without a `TimeProvider`.

**History for people, checkpoint for Warden**
- New changes are added at the end of `history.jsonl` (JSON Lines). A damaged line, for example after a power failure, does not affect the others. Only once most lines are no longer needed, the file is rewritten.
- `checkpoint.json` is small and always replaced completely: Warden writes a new file and then renames it. The old state is therefore kept if something goes wrong in the meantime.
- On Windows, a file cannot be replaced while another program is reading it. The new state is therefore first saved as `checkpoint.new.json`, which then replaces the old one. If this is not possible, both files stay, and Warden uses the new one until the next attempt works.
- Both files are saved in the background. A slow or full disk must never delay a failover.

**Outbox: first save, then send**
- The state changes at the beginning of a failover, but its alert only follows at the end. If Warden saved the new state in between and crashed, nobody would know about the outage. During a check, the state is therefore only saved together with a new email.
- After "SERVICE RECOVERED", an old state would be dangerous: If Warden crashed and the service failed again, it would continue the old outage, and nobody would know about the new one. An email is therefore only sent after it has been saved together with the current state. If this does not work, Warden deletes the old state, even if it may then repeat some alerts. An alert is more important than saving it, so Warden waits no longer than 10 seconds for this. If the old state may still exist, the log says what to do before the next restart.
- This guarantees that alerts are sent at least once, not exactly once. If Warden crashes right after it has sent an email, it sends it again.
- The random simulation also restarts Warden and the whole server, and lets Warden crash before its last checks have been saved. After every check, it compares what the admin knows with what is really happening.

**The failover is repeated after a restart**
- A saved outage does not say which services are running now. A restart of the server can start both of them, but if they use the same port, only one of them can work. Continuing the outage without any action could therefore leave users without a service.
- If the main service still fails, Warden repeats the complete failover, but without a second alert. The only difference: The fallback may be in use, so a single failed check does not interrupt it. A test compares thousands of such situations with a normal failover. The services must never be in a worse state.

**Fire-and-forget for email dispatch**
- If awaited, an email could block the monitoring tick for more than 4 minutes: up to 4 attempts of 1 minute each, plus the pauses (2s + 4s + 8s)
- `Task.Run` decouples SMTP dispatch from the health-check cycle; failures still reach the logger
- The emails of a pair are sent one after another, so they arrive in the right order
- When Warden is stopped, it waits up to 30 seconds for emails that are still being sent. The remaining ones are saved for its next start.

**Only a health check can be cancelled, not a start or a stop**
- `StartAsync` and `StopAsync` of a target intentionally have no `CancellationToken`, so the host shutdown cannot be passed on to them by mistake
- Stopping Warden must not abort a running switch. Otherwise, a container or a service could be left half-stopped without a replacement.
- Instead: each request to Docker has its own time limit of 30 seconds. For a stop, the container's own stop timeout is added.
- Warden never changes that stop timeout (`WaitBeforeKillSeconds` is not set). Otherwise, Docker could kill a database before it has written its data.

---

## 🔄 Continuous Integration (CI)

This project uses a standardized GitHub Actions pipeline (`.github/workflows/ci.yml`) to ensure code quality and stability. It runs for every push and pull request to `master`:

- **Build & Test**: Runs on Windows and Linux. Builds the solution in Release mode and runs all xUnit tests, including the architecture tests and the tests of the dashboard pages (bUnit). Then it publishes Warden, starts it, checks that it really monitors something, that the dashboard answers, and that it keeps its history after a restart (`tests/smoke-test.sh`). The coverage of both test projects is merged into one report, which is shown in the job summary and uploaded as an artifact. Generated code does not count. The job fails if the tests cover less than 95 % of the lines.
- **Demo**: Builds the [demo](#-demo) and plays it with real containers: outage, failover, alert and the return to the main server (`demo/test.sh`).
- **Linting**: Checks the formatting and the rules in `.editorconfig` via `dotnet format --verify-no-changes`. In the CI, compiler warnings are errors.
- **Security**: Checks all NuGet packages for known vulnerabilities, including packages that are only used by other packages. The job fails if the severity is high or critical, or if the packages cannot be checked.

**Dependabot** suggests updates for NuGet packages, GitHub Actions and Docker images every week, but only if they are at least 14 days old. Security updates do not have to wait.

---

## 📄 Changelog and License

All important changes are in the [changelog](CHANGELOG.md). Warden is available under the [MIT License](LICENSE).

