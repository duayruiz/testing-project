# WORKLOG

Running notes for the assessment. Commands are what I actually ran, output is trimmed.
Scanner is **Trivy** (0.76.2), not Grype.

Machine: MacBook (arm64), Homebrew. dotnet SDK 8.0.134, Docker CLI 29.7.1 + buildx 0.39.1,
Docker Engine 29.5.2 running in a Colima 0.10.3 VM, Trivy 0.76.2.

## Setup problems before I could start

- No Docker engine. Docker Desktop is not on this Mac any more, only the `docker` CLI and its old
  config were left, so every command failed with
  `failed to connect to the docker API at unix:///.../docker.sock`.
  Installed Colima instead of putting Desktop back: `brew install colima && colima start --cpu 2 --memory 4`.
- `brew install dotnet@8` works but prints
  `Deprecated because it is not supported upstream!`. .NET 8 went out of support on 2026-11-10.
  The assessment asks for .NET 8 so I stayed on it, but this came back to bite me in the image
  scan (see Part 2). In a real service I would be moving this to .NET 10 instead.
- dotnet@8 is keg-only, so `dotnet` was not on PATH until I added `/opt/homebrew/opt/dotnet@8/bin`.

## Part 1 - service

```
dotnet new webapi -n OrderService --use-controllers false
dotnet new sln -n OrderService
dotnet new xunit -n OrderService.Tests
dotnet sln add OrderService OrderService.Tests
dotnet add OrderService.Tests reference OrderService
dotnet add OrderService.Tests package Microsoft.AspNetCore.Mvc.Testing --version 8.0.34
dotnet new gitignore
```

Changes to the template:

- Removed the weatherforecast sample and `OrderService.http`. Kept Swagger (Development only).
- Removed `app.UseHttpsRedirection()`. The container only listens on plain HTTP 8080, TLS would
  sit in front of it. With the redirect left in, it just logs a warning that it can't find an https port.
- `/health` returns 200 and `{"status":"healthy"}`.
- `/version` reads `APP_VERSION` on every request and falls back to `dev`. I treat an empty value
  as not set, otherwise `APP_VERSION=` would return an empty body.
- Added `public partial class Program { }` so the test project can boot the app with
  `WebApplicationFactory<Program>`. Three tests: health, version default, version from env.

Local run:

```
$ dotnet run
Now listening on: http://localhost:5084

$ curl -i http://localhost:5084/health
HTTP/1.1 200 OK
Content-Type: application/json; charset=utf-8
{"status":"healthy"}

$ curl http://localhost:5084/version
dev

$ APP_VERSION=1.0.0-test dotnet run
$ curl http://localhost:5084/version
1.0.0-test
```

### Format check

Wrote a small `.editorconfig` by hand instead of `dotnet new editorconfig` (that one is a few
hundred lines and I wanted to be able to read mine). First run of the check failed on a file from
the xunit template, not on my code:

```
$ dotnet format --verify-no-changes
OrderService.Tests/GlobalUsings.cs(1,20): error FINALNEWLINE: Fix final newline. Insert '\n'.
```

Fixed with `dotnet format`. To be sure the check really fails a build I appended a badly formatted
class to Program.cs: exit code 2 and a list of WHITESPACE errors. Reverted it, exit code 0.

## Part 2 - scanning

### NuGet

First scan was not clean, and not because of anything I added:

```
$ dotnet list package --vulnerable --include-transitive
The given project `OrderService` has no vulnerable packages given the current sources.
Project `OrderService.Tests` has the following vulnerable packages
   [net8.0]:
   Transitive Package                    Resolved   Severity   Advisory URL
   > System.Net.Http                     4.3.0      High       https://github.com/advisories/GHSA-7jgj-8wvc-jh57
   > System.Text.RegularExpressions      4.3.0      High       https://github.com/advisories/GHSA-cmhx-cq75-c4mj
```

The .NET 8 xunit template still pins xunit 2.4.2, which drags in those old System.* packages.
Updated xunit to 2.9.3, xunit.runner.visualstudio to 4.0.1 and Microsoft.NET.Test.Sdk to 18.12.0,
tests still pass, scan clean. Worth noting: the test project never ends up in the image, so the
Trivy image scan would never have seen this. Only the NuGet report covers it.

Then the deliberate one:

```
$ dotnet add OrderService package Newtonsoft.Json --version 9.0.1
warn : NU1903: Package 'Newtonsoft.Json' 9.0.1 has a known high severity vulnerability, https://github.com/advisories/GHSA-5crp-9r3c-p9vr

$ dotnet list package --vulnerable --include-transitive
Project `OrderService` has the following vulnerable packages
   [net8.0]:
   Top-level Package      Requested   Resolved   Severity   Advisory URL
   > Newtonsoft.Json      9.0.1       9.0.1      High       https://github.com/advisories/GHSA-5crp-9r3c-p9vr
$ echo $?
0
```

Exit code is 0 even with a finding. That is why this step can only be a report in the pipeline
unless you grep the output yourself.

### Dockerfile

Two stages: `sdk:8.0` to restore and publish, `aspnet:8.0` to run. The csproj is copied and restored
before the rest of the source so the restore layer is only rebuilt when dependencies change.
`dotnet publish -c Release` without `-r` or `--self-contained` gives a framework-dependent build
that needs the runtime from the aspnet image. `/p:UseAppHost=false` skips the native launcher since
the entrypoint is `dotnet OrderService.dll` anyway. `.dockerignore` keeps `bin/`, `obj/`, `.git` and
the test project out of the build context.

Things that went wrong:

- The very first `docker build` sat for more than 10 minutes pulling the sdk image. I killed it and
  ran it again and it finished normally. I don't know what the first one was stuck on.
- `docker build` printed `DEPRECATED: The legacy builder is deprecated`. Buildx was not installed:
  `~/.docker/cli-plugins/docker-buildx` was a dead link into the old Docker.app. The image built
  fine with the legacy builder, but CI uses buildx and I wanted the same builder locally, so:
  `brew install docker-buildx` (0.39.1) and re-pointed that link at the Homebrew binary.
  Rebuilt and re-ran the gate scan with buildx, same result.
- I started with the HEALTHCHECK from the brief (`curl -f http://localhost:8080/health`). The
  container never went healthy:

  ```
  $ docker inspect check --format '{{range .State.Health.Log}}{{.ExitCode}} {{.Output}}{{end}}'
  1 /bin/sh: 1: curl: not found
  ```

  `aspnet:8.0` has no curl or wget. I could `apt-get install curl`, but that is more packages in
  the runtime image and more for the scanner to complain about, only for a health probe. I took
  the HEALTHCHECK out and the deploy job checks `/health` from outside. Also, a plain `docker run`
  does nothing with an unhealthy status anyway, it is only a label in `docker ps`.

### Non-root

> why do we care if the container runs as root, and what did you have to change to make USER appuser actually work?

Why: root inside the container is uid 0 on the host kernel too (no user namespace remapping by
default). If someone gets code execution through the app they are root in that container: they can
replace the binaries, install tools, read anything that is mounted, and any container escape or a
badly mounted host path or docker socket turns into root on the host. As an unprivileged user the
same bug gives a lot less.

What I had to change: honestly less than I expected, and I checked instead of assuming.

```
$ docker exec check whoami
appuser
$ docker exec check id
uid=1000(appuser) gid=1000(appuser) groups=1000(appuser),100(users)
$ docker exec check ls -ld /app
drwxr-xr-x 1 root root 4096 Dec  4 00:49 /app
$ docker exec check sh -c 'touch /app/x'
touch: cannot touch '/app/x': Permission denied
```

- `adduser` has to run while still root, so it goes before `USER appuser`.
- Port: I expected to have to move off port 80, since a non-root user normally can't bind below
  1024. The .NET 8 images already default to 8080 (`ASPNETCORE_HTTP_PORTS`), so there was nothing
  to move, only EXPOSE and publish 8080. I also tried `-e ASPNETCORE_HTTP_PORTS=80` as appuser out
  of curiosity and it worked: Docker sets `net.ipv4.ip_unprivileged_port_start=0` inside
  containers. I would still not rely on that, other runtimes don't all do it.
- File permissions on /app: the published files are copied as root and are world-readable, so
  appuser can read and run them but not change them. I left it like that on purpose and did not
  `--chown` them to appuser. The app never writes to /app, and an app user that can't overwrite
  its own binaries is what I want. If the service wrote files (logs, uploads, sqlite) it would need
  one writable directory owned by appuser or a volume, not the whole of /app.
- The .NET 8 images already ship a non-root user (`app`), so `USER app` would also work
  without adduser. I followed the brief and created appuser.

### Trivy

First attempt did not even get to scanning:

```
$ trivy image orderservice:local
FATAL ... failed to download vulnerability DB ... error getting credentials - err: exec: "docker-credential-desktop": executable file not found in $PATH
```

Leftover from Docker Desktop: `~/.docker/config.json` still had `"credsStore": "desktop"` and that
helper binary is gone. To keep going I first pointed the client at an empty config and at the
Colima socket:

```
export DOCKER_CONFIG=/tmp/dockercfg      # contains only {}
export DOCKER_HOST=unix://$HOME/.colima/default/docker.sock
```

Later I did the proper fix: backed up the file and removed the `credsStore` line. Trivy now runs
in a plain terminal and finds the engine through the `colima` docker context.

Unfiltered scan with the vulnerable package in:

```
$ trivy image orderservice:local
orderservice:local (debian 12.15)
Total: 258 (UNKNOWN: 9, LOW: 99, MEDIUM: 119, HIGH: 30, CRITICAL: 1)

app/OrderService.deps.json (dotnet-core)
Total: 1 (UNKNOWN: 0, LOW: 0, MEDIUM: 0, HIGH: 1, CRITICAL: 0)
│ Newtonsoft.Json │ CVE-2024-21907 │ HIGH │ fixed │ 9.0.1 │ 13.0.1 │ Improper Handling of Exceptional Conditions in Newtonsoft.Json │
```

Trivy finds the app-level one by reading `OrderService.deps.json` in the image. Exit code is 0
here as well, it only fails when `--exit-code 1` is passed.

Fix and re-scan with the gate filter:

```
$ dotnet add OrderService package Newtonsoft.Json --version 13.0.1
$ docker build -t orderservice:local .
$ trivy image --severity HIGH,CRITICAL --ignore-unfixed --exit-code 1 orderservice:local
orderservice:local (debian 12.15)     Total: 6 (HIGH: 6, CRITICAL: 0)
app/OrderService.deps.json            0
$ echo $?
1
```

The Newtonsoft finding is gone but the gate still fails, on the base image:

```
│ libpam-modules     │ CVE-2025-6020   │ HIGH │ fixed │ 1.5.2-6+deb12u2 │ 1.5.2-6+deb12u3         │
│ libpam-modules-bin │                 │      │       │                 │                         │
│ libpam-runtime     │                 │      │       │                 │                         │
│ libpam0g           │                 │      │       │                 │                         │
│ libzstd1           │ CVE-2026-124851 │      │       │ 1.5.4+dfsg2-5   │ 1.5.4+dfsg2-5+deb12u1   │
│ zlib1g             │ CVE-2026-85091  │      │       │ 1:1.2.13.dfsg-1 │ 1:1.2.13.dfsg-1+deb12u1 │
```

`docker inspect mcr.microsoft.com/dotnet/aspnet:8.0` says the image was created 2026-11-10, the
day .NET 8 support ended. Microsoft is not rebuilding it any more, so Debian fixes that came out
since then are not in it and never will be. Options I looked at:

1. `.trivyignore` the six CVEs. No, that is turning the gate off.
2. Another 8.0 variant (alpine, chiseled). Smaller, but frozen on the same date.
3. Move to .NET 10. The right answer for a real service, out of scope here.
4. `apt-get upgrade` in the runtime stage. Took this one.

```
$ docker build -t orderservice:local .
6 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.
$ trivy image --severity HIGH,CRITICAL --ignore-unfixed --exit-code 1 orderservice:local
orderservice:local (debian 12.15)     0
app/OrderService.deps.json            0
$ echo $?
0
$ trivy image orderservice:local | grep Total
Total: 247 (UNKNOWN: 9, LOW: 99, MEDIUM: 114, HIGH: 24, CRITICAL: 1)
```

So the gate is green while the image still has 24 HIGH and 1 CRITICAL with no fix available. That
is what `--ignore-unfixed` is hiding. The other thing apt can't fix: the .NET runtime inside the
image stays at 8.0.34 forever.

Downside of `apt-get upgrade` in a Dockerfile: Docker caches that layer, so "upgrade" really means
"upgrade as of the day the layer was built". I added `ARG APT_REFRESH` in front of it and CI passes
today's date. Tested locally with both builders: same date twice, every step comes from cache.
Next day's date, apt runs again (`6 upgraded`) and the build stage (restore/publish) is still CACHED.

## Part 3 - GitHub Actions

Layout (diagram in [docs/pipeline.md](docs/pipeline.md)):

```
format ──┐
test ────┼──> image (build + Trivy gate) ──> push (main) ──> deploy (main)
dependency-scan (report only, nothing waits for it)
```

Decisions:

- **Separate jobs.** format, test and dependency-scan start together. image `needs: [format, test]`,
  push `needs: [image]`, deploy `needs: [push]`. A failed format or test means image is skipped,
  and everything after it.
- **dependency-scan is report only.** Nothing needs it and it has `continue-on-error: true`. Output
  goes to the job summary, plus a warning annotation if anything is found (grep, because of the
  exit code 0 above). The gate for app dependencies is the Trivy scan of the image.
- **Push is its own job and gets the image as a file.** The sample in the brief runs `docker build`
  a second time in the push job, which means the image that is pushed is not the one that was
  scanned. I `docker save` the scanned image, upload it as an artifact, and the push job does
  `docker load` and `docker push`. It also means the build+scan job, which runs on every PR and
  runs a third-party scanner action, only has a read-only token. `packages: write` exists in one
  job and that job only runs on main.
- **Deploy condition.** The sample has `if: always() && (ref == main || inputs.redeploy_only)`.
  `always()` removes the built-in "needs succeeded" check, so with that line deploy would also run
  on main when the push job failed. Mine is
  `!cancelled() && ref == main && not a PR && (needs.push.result == 'success' || inputs.redeploy_only)`.
  I need the status function because on a redeploy the push job is skipped, and a job whose
  `needs` was skipped is skipped too unless you say otherwise.
- **workflow_dispatch.** Two inputs. `redeploy_only` skips format/test/scan/image/push and runs
  deploy alone. `image_tag` picks which image, empty means the HEAD commit of main. That makes it a
  rollback button as well. Default for `redeploy_only` is false so that skipping the gates is
  something you have to tick. The tag goes into the script through an env var and not `${{ }}`
  inside the shell line, so whatever is typed in the box can't be run as a command.
- **Caching.** NuGet: `actions/cache` on `~/.nuget/packages`, key is a hash of the csproj files.
  Docker: buildx with `cache-from/cache-to: type=gha`, `mode=max` so the build stage layers are
  cached and not only the final stage.
- **Tags.** Images are tagged with the full commit SHA only. No `latest`, deploy always names an
  exact commit and `/version` tells you which one is running.
- **Pinning.** `actions/*` on major version tags. Third-party actions (docker/*, trivy-action) on
  full commit SHAs with the version in a comment. trivy-action is the reason: in March 2026 its
  version tags were force-pushed to a malicious commit that stole secrets from runners. A SHA
  can't be moved.
- **Versions.** The brief's sample uses checkout@v4, cache@v4 and so on. I looked up what is
  current (checkout v7, setup-dotnet v6, cache v6, build-push v7) and used those.
- `concurrency`: a new push to a PR cancels the older run. Runs on main are not cancelled, they
  queue, so two deploys can't overlap.

### Runs

| What | Run | Result |
|---|---|---|
| First run on main (cold caches) | [#1](https://github.com/duayruiz/testing-project/actions/runs/47248332998) | green first time, 3m 49s total. format 37s, test 51s, dependency-scan 27s, image 2m 14s, push 22s, deploy 12s. image.tar artifact 89 MB |
| Second run on main (warm caches) | [#2](https://github.com/duayruiz/testing-project/actions/runs/47248955560) | green, 2m 34s total (was 3m 49s). image 2m 14s -> 1m 05s (docker layer cache), test 51s -> 29s (NuGet cache). format 42s and dependency-scan 25s did not really move. Logs: run 1 says `Cache not found` in all three dotnet jobs and 0 CACHED docker steps, run 2 says `Cache restored from key: nuget-Linux-403b...` and 9 CACHED docker steps |
| PR with a formatting error | [PR #1](https://github.com/duayruiz/testing-project/pull/1), [run #3](https://github.com/duayruiz/testing-project/actions/runs/48649826956) | red. format failed with exit code 2 (`error WHITESPACE` on Program.cs line 28). test and dependency-scan green because they run in parallel. image, push and deploy skipped |
| PR with Newtonsoft.Json 9.0.1 | [PR #2](https://github.com/duayruiz/testing-project/pull/2), [run #4](https://github.com/duayruiz/testing-project/actions/runs/48649832827) | red. format and test green. dependency-scan green with a warning annotation and the package listed in the summary. image failed at the Trivy step: `Total: 1 (HIGH: 1, CRITICAL: 0)`, CVE-2024-21907, exit code 1. No image.tar was uploaded. push and deploy skipped |
| Manual redeploy (redeploy_only) | [run #5](https://github.com/duayruiz/testing-project/actions/runs/48649880618) | green in 19s. Only deploy ran, the other five jobs show as skipped. Pulled the image for HEAD of main (`09a5f70...`) and `/version` returned that SHA |
| Manual redeploy of an older tag | [run #6](https://github.com/duayruiz/testing-project/actions/runs/48650028851) | green. `image_tag` set to the first image (`bff853c...`), deploy pulled it and `/version` returned `bff853c...`. This is the rollback path |

Both PRs stay open and unmerged on purpose, they are only there as evidence.

Not tested: a gate failing on a push straight to main. I did not want to leave main red for that. It is the same `needs` chain the PRs went through, plus the `needs.push.result == 'success'` check on deploy.

## Part 4 - deploy

The deploy target is the Actions runner itself. There is no real host, and the container goes away
with the runner when the job ends. The job is written as if the host stayed around:

1. `docker pull` the tag first. If the tag doesn't exist the job fails before anything running is touched.
2. Remember which image the current container runs (`docker inspect`), then `docker stop` / `docker rm`
   with `|| true` so it works whether or not a container exists.
3. `docker run -d --name orderservice --restart unless-stopped -p 8080:8080 -e APP_VERSION=$TAG`.
4. Poll `/version` for up to 30s until it equals the tag, then hit `/health`. If it never matches:
   print the container logs, fail the job, and start the previous image again if there was one.

On a hosted runner there is never a previous container, so the stop/rm and the rollback do nothing
there. I ran the same commands against Colima to check those paths:

```
=== deploy aaa111 (nothing running)
previous=''
{"status":"healthy"}
deployed aaa111

=== deploy bbb222 (same container name, replaces aaa111)
previous='ghcr.io/duayruiz/orderservice:aaa111'
{"status":"healthy"}
deployed bbb222

=== deploy an image with a broken entrypoint
previous='ghcr.io/duayruiz/orderservice:bbb222'
expected version broken, got ''
rolling back to ghcr.io/duayruiz/orderservice:bbb222
$ curl localhost:8080/version
bbb222

=== restart policy: kill PID 1 inside the container
RestartCount=1
$ curl localhost:8080/version
bbb222
```

(Small one: the first time I ran this, `docker tag orderservice:local $IMAGE:aaa111` failed with
`invalid reference format`. In zsh `$IMAGE:a` is a modifier that turns the value into an absolute
path. `${IMAGE}:aaa111` works. Not a problem on the runner, that is bash.)

> what's the actual risk of docker run with no restart policy and no health-based rollback, and what's the smallest change that reduces it?

No restart policy: if the process crashes, gets OOM-killed, or the host or Docker daemon restarts,
the container stays down until a person notices. Nothing brings it back.

No health-based rollback: the deploy removes the old container before it knows the new one works.
If the new image starts and dies, or starts and answers wrong, the old version is already gone, the
pipeline is green and the service is down. Even a good deploy has a few seconds of downtime because
there is one container on one port.

Smallest change, and what I did: `--restart unless-stopped`, plus a check after `docker run` that
fails the job and re-runs the previous image. That covers "crashed" and "bad release". It does not
cover a process that is still alive but hung, because a restart policy only reacts to the container
exiting. That needs something that acts on health checks, which is an orchestrator's job (see the
last question in Part 5).

## Part 5 - written

**Format check, test, security scan in parallel?**

Yes, and that is how the workflow is set up. What I gain is time, and seeing every failure in one
run instead of fixing format, pushing, and then finding out the tests are red too. What it costs:
every job is a fresh VM, so checkout, setup-dotnet and restore happen three times and I pay for
three sets of runner minutes. A formatting error no longer stops the tests from running. The real
risk is ordering of side effects. Anything that publishes has to wait for all of them through
`needs`, otherwise an image could be pushed while tests are still failing. The image scan itself
can't join the parallel group because it needs the built image, so it stays after the build inside
the image job.

**Where do secrets live? Blast radius of a leak into a log?**

There is one secret, the `GITHUB_TOKEN` that Actions creates for each job. No PAT and nothing
stored in repo secrets. Its permissions are set in the workflow: `contents: read` by default,
`packages: write` only in push, `packages: read` only in deploy. It stops working when the job ends.

If it showed up in a log: GitHub masks the exact value, but not if it gets base64'd or split, and
logs on a public repo are readable by anyone. For this token the damage is limited to the minutes
the job is still running and to this repo. The worst case is the push job's token, where someone
could push a different image under the tag that deploy is about to pull. With a long-lived PAT like
the `GHCR_TOKEN` in the sample it would be much worse: valid until someone revokes it, and good for
every package that user can write to. Then it is revoke, rotate, and check what got pushed.

Things I did to keep it small: read-only default permissions, write only in the main-only job,
third-party actions pinned to SHAs (an action runs with the job's token), no `pull_request_target`,
dispatch input passed through env.

**--ignore-unfixed and a CVE that gets a fix next month**

The gap is that the scan only runs when someone pushes. The image that is deployed today was clean
by the gate's definition today. Next month a fix is released, the CVE stops being "unfixed", and the
running image is now something the gate would reject, but nobody is told because nothing re-scans
it. I hit the small version of this already: the frozen `aspnet:8.0` base had six HIGH findings
with fixes available and I only saw them because I happened to build that day.

To close it: a scheduled workflow (nightly cron) that scans the image that is actually deployed,
pulled from GHCR by tag, with the same filter, and fails or opens an issue when it stops being
clean. Then rebuild to pick up the fix, which my Dockerfile does through the apt layer and the date
build arg. Dependabot or Renovate for the base image tag and NuGet packages covers the cases where
the fix is a version bump. I would also keep a report of the unfixed HIGH/CRITICAL ones somewhere
visible, since right now those 25 are invisible in a green run. I have not built the scheduled
scan, this is the next thing I would add.

**3 replicas behind a load balancer**

Smallest realistic step: stop treating it as `docker run` on one box. Either Docker Swarm or
compose with `deploy.replicas: 3` and a reverse proxy in front (nginx, Traefik), or, if Kubernetes
is already there, a Deployment with 3 replicas, a Service, and readiness/liveness probes on
`/health`. In both cases the pipeline's deploy step changes from stop/rm/run to "set the image tag
and let the platform roll it", which also gives rolling updates and health-based rollback instead of
my shell version of it.

What I would not try to solve in the Dockerfile: anything about how many copies run or how traffic
reaches them. Replica count, load balancing, health-based routing, rolling updates, TLS
termination, and config/secrets per environment all live outside the image. The image's side of the
deal is already there: stateless, listens on one port, config through env vars, a `/health`
endpoint, and it runs as non-root.

## Not done / would do next

- Scheduled re-scan of the deployed image (see above).
- SBOM and image signing (cosign) on push, and deploy by digest instead of tag.
- Move off .NET 8.
- A real deploy target. The runner deploy proves the commands, nothing more.
