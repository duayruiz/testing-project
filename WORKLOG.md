# WORKLOG

Notes I kept while doing the assessment. The commands are the ones I ran, I only cut the output down so it's readable.

Scanner: **Trivy** (0.76.2). I didn't use Grype.

My machine: MacBook (arm64) with Homebrew. dotnet SDK 8.0.134, Docker CLI 29.7.1 with buildx 0.39.1, Docker Engine 29.5.2 running inside a Colima 0.10.3 VM, Trivy 0.76.2.

## Setup problems before I could start

- Docker didn't work at all. Docker Desktop is not on this Mac any more, only the `docker` CLI and its old config were still there, so every command gave me `failed to connect to the docker API at unix:///.../docker.sock`. I installed Colima instead of reinstalling Desktop: `brew install colima && colima start --cpu 2 --memory 4`.
- `brew install dotnet@8` works but it tells you `Deprecated because it is not supported upstream!`. .NET 8 support ended on 2026-11-10. The assessment says .NET 8 so I kept it, but it gave me trouble later in the image scan (Part 2). For a real service I'd go to .NET 10.
- dotnet@8 from brew is keg-only, so `dotnet` wasn't found until I put `/opt/homebrew/opt/dotnet@8/bin` in my PATH.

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

What I changed from the template:

- Deleted the weatherforecast example and `OrderService.http`. Swagger stays, but only in Development.
- Took out `app.UseHttpsRedirection()`. The container only talks plain HTTP on 8080 and TLS would be handled by whatever is in front of it. If you leave it in, it just logs a warning that it can't find an https port.
- `/health` gives 200 and `{"status":"healthy"}`.
- `/version` reads `APP_VERSION` every time it's called, and returns `dev` if it isn't set. An empty value counts as not set, if not `APP_VERSION=` would give back an empty response.
- Added `public partial class Program { }`. It's only there so the tests can start the app with `WebApplicationFactory<Program>`. There are 3 tests: health, version default, version from the env var.

Running it locally:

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

I wrote a short `.editorconfig` myself. `dotnet new editorconfig` gives you a few hundred lines and I wanted one I can actually read and explain. The first time I ran the check it failed, but on a file that came from the xunit template, not on something I wrote:

```
$ dotnet format --verify-no-changes
OrderService.Tests/GlobalUsings.cs(1,20): error FINALNEWLINE: Fix final newline. Insert '\n'.
```

`dotnet format` fixed it. I also wanted to see it fail for real, so I pasted a badly formatted class at the end of Program.cs. Exit code 2 and a list of WHITESPACE errors. Removed it and the exit code was 0 again.

## Part 2 - scanning

### NuGet

The first scan already had findings, before I added anything on purpose:

```
$ dotnet list package --vulnerable --include-transitive
The given project `OrderService` has no vulnerable packages given the current sources.
Project `OrderService.Tests` has the following vulnerable packages
   [net8.0]:
   Transitive Package                    Resolved   Severity   Advisory URL
   > System.Net.Http                     4.3.0      High       https://github.com/advisories/GHSA-7jgj-8wvc-jh57
   > System.Text.RegularExpressions      4.3.0      High       https://github.com/advisories/GHSA-cmhx-cq75-c4mj
```

This comes from the xunit template. In .NET 8 it still uses xunit 2.4.2 and that pulls those old System.* packages. I updated xunit to 2.9.3, xunit.runner.visualstudio to 4.0.1 and Microsoft.NET.Test.Sdk to 18.12.0. Tests still pass and the scan is clean.

One thing I noticed here: the test project is not part of the image, so Trivy scanning the image would never show this. The NuGet report is the only place it appears.

Now the one I added on purpose:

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

Look at the exit code, it's 0 even when it finds something. So in a pipeline this command can't block anything by itself, you would have to grep the output. That's why I use it only as a report.

### Dockerfile

Two stages. `sdk:8.0` does the restore and publish, `aspnet:8.0` runs the app. I copy the csproj and restore first, and only then copy the rest of the code, so when I change code Docker doesn't have to restore the packages again.

`dotnet publish -c Release` with no `-r` and no `--self-contained` is a framework-dependent build, meaning it needs the runtime that's already in the aspnet image. `/p:UseAppHost=false` because I start it with `dotnet OrderService.dll` so I don't need the native launcher. The `.dockerignore` keeps `bin/`, `obj/`, `.git` and the test project out of the build.

Problems I had:

- My first `docker build` was stuck for more than 10 minutes pulling the sdk image. I killed it, ran it again and it worked. I never found out why the first one got stuck.
- `docker build` showed `DEPRECATED: The legacy builder is deprecated`. Buildx wasn't installed, `~/.docker/cli-plugins/docker-buildx` was a broken link pointing to the old Docker.app. The build worked anyway with the legacy builder, but the pipeline uses buildx and I wanted the same thing locally. So `brew install docker-buildx` (0.39.1) and I pointed that link to the brew binary. Built and scanned again with buildx, same result.
- I started with the HEALTHCHECK from the brief (`curl -f http://localhost:8080/health`). The container never became healthy:

  ```
  $ docker inspect check --format '{{range .State.Health.Log}}{{.ExitCode}} {{.Output}}{{end}}'
  1 /bin/sh: 1: curl: not found
  ```

  There is no curl or wget in `aspnet:8.0`. I could install curl with apt, but then I'm adding packages to the runtime image (and more things for the scanner to find) only to do a health check. So I removed the HEALTHCHECK and the deploy job checks `/health` from outside. Also with a plain `docker run` nothing happens when a container is unhealthy, it's just a status you see in `docker ps`.

### Non-root

> why do we care if the container runs as root, and what did you have to change to make USER appuser actually work?

Why we care: root in the container is the same uid 0 for the host kernel, Docker doesn't remap users by default. So if someone manages to run code through the app, they are root in there. They can change the binaries, install whatever they want, read everything that's mounted. And if there is a container escape, or someone mounted a host folder or the docker socket, that becomes root on the host. With a normal user the same bug gets them much less.

What I had to change: less than I thought. I didn't want to just assume it works so I checked:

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

- `adduser` needs root, so it has to come before `USER appuser` in the Dockerfile.
- The port. I thought I'd have to move away from port 80 because a non-root user normally can't use ports below 1024. But the .NET 8 images already listen on 8080 by default (`ASPNETCORE_HTTP_PORTS`), so I only had to EXPOSE and publish 8080. I also tried `-e ASPNETCORE_HTTP_PORTS=80` as appuser and it actually worked, because Docker sets `net.ipv4.ip_unprivileged_port_start=0` inside containers. I still wouldn't count on that, not every runtime does it.
- Permissions on /app. The files are copied as root and anyone can read them, so appuser can run the app but can't modify it. I left it like this on purpose and didn't `--chown` to appuser. The app doesn't write anything in /app, and I prefer that the app user can't overwrite its own binaries. If the service had to write files (logs, uploads, a sqlite file) I'd give it one folder owned by appuser or a volume, not all of /app.
- The .NET 8 images come with a non-root user already (`app`), so `USER app` works too without creating one. I created appuser because that's what the brief asks.

### Trivy

The first try didn't even start scanning:

```
$ trivy image orderservice:local
FATAL ... failed to download vulnerability DB ... error getting credentials - err: exec: "docker-credential-desktop": executable file not found in $PATH
```

Another thing left behind by Docker Desktop. `~/.docker/config.json` still had `"credsStore": "desktop"` and that helper doesn't exist any more. To continue I pointed the client to an empty config and to the Colima socket:

```
export DOCKER_CONFIG=/tmp/dockercfg      # contains only {}
export DOCKER_HOST=unix://$HOME/.colima/default/docker.sock
```

Later I fixed it properly: made a backup of the file and deleted the `credsStore` line. Now Trivy works in a normal terminal and finds the engine through the `colima` docker context.

Full scan with the vulnerable package still in:

```
$ trivy image orderservice:local
orderservice:local (debian 12.15)
Total: 258 (UNKNOWN: 9, LOW: 99, MEDIUM: 119, HIGH: 30, CRITICAL: 1)

app/OrderService.deps.json (dotnet-core)
Total: 1 (UNKNOWN: 0, LOW: 0, MEDIUM: 0, HIGH: 1, CRITICAL: 0)
│ Newtonsoft.Json │ CVE-2024-21907 │ HIGH │ fixed │ 9.0.1 │ 13.0.1 │ Improper Handling of Exceptional Conditions in Newtonsoft.Json │
```

Trivy finds the Newtonsoft one because it reads `OrderService.deps.json` inside the image. Same as before, the exit code is 0. It only fails if you pass `--exit-code 1`.

Fixed the package and scanned again with the gate filter:

```
$ dotnet add OrderService package Newtonsoft.Json --version 13.0.1
$ docker build -t orderservice:local .
$ trivy image --severity HIGH,CRITICAL --ignore-unfixed --exit-code 1 orderservice:local
orderservice:local (debian 12.15)     Total: 6 (HIGH: 6, CRITICAL: 0)
app/OrderService.deps.json            0
$ echo $?
1
```

Newtonsoft is gone but the gate still fails, now because of the base image:

```
│ libpam-modules     │ CVE-2025-6020   │ HIGH │ fixed │ 1.5.2-6+deb12u2 │ 1.5.2-6+deb12u3         │
│ libpam-modules-bin │                 │      │       │                 │                         │
│ libpam-runtime     │                 │      │       │                 │                         │
│ libpam0g           │                 │      │       │                 │                         │
│ libzstd1           │ CVE-2026-124851 │      │       │ 1.5.4+dfsg2-5   │ 1.5.4+dfsg2-5+deb12u1   │
│ zlib1g             │ CVE-2026-85091  │      │       │ 1:1.2.13.dfsg-1 │ 1:1.2.13.dfsg-1+deb12u1 │
```

I looked at the image with `docker inspect mcr.microsoft.com/dotnet/aspnet:8.0` and it was created on 2026-11-10, which is the day .NET 8 support ended. So Microsoft stopped rebuilding it, and any Debian fix released after that date is not in the image and won't be. What I considered:

1. Put the six CVEs in a `.trivyignore`. No, that's basically disabling the gate.
2. Use another 8.0 image (alpine, chiseled). They're smaller but frozen on the same date.
3. Move to .NET 10. That's what I'd do for a real service, but the assessment is on .NET 8.
4. Run `apt-get upgrade` in the runtime stage. I went with this.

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

So the gate passes, but the image still has 24 HIGH and 1 CRITICAL that have no fix yet. That's exactly what `--ignore-unfixed` doesn't show you. And apt can't do anything about the .NET runtime in the image, that stays on 8.0.34.

The problem with `apt-get upgrade` in a Dockerfile is the cache. Docker keeps that layer, so it's really "upgraded the day the layer was built" and not today. To deal with that I put an `ARG APT_REFRESH` before it and the pipeline passes the current date. I tested it locally with both builders: with the same date everything comes from cache, with the next day's date apt runs again (`6 upgraded`) and the build stage is still CACHED.

A week later the pipeline showed the same thing for real: run #1 on Dec 4 had `6 upgraded` in that layer, run #7 on Dec 10 had `16 upgraded`. Ten more package updates in one week on an image that nobody rebuilds.

## Part 3 - GitHub Actions

The diagram is in [docs/pipeline.md](docs/pipeline.md). Short version:

```
format ──┐
test ────┼──> image (build + Trivy gate) ──> push (main) ──> deploy (main)
dependency-scan (report only, nothing waits for it)
```

How I built it and why:

I went with separate jobs. format, test and dependency-scan start at the same time. image has `needs: [format, test]`, push has `needs: [image]`, deploy has `needs: [push]`. If format or test fails, image is skipped and so is everything after.

dependency-scan only reports. No job needs it and it has `continue-on-error: true`. The output goes to the job summary, and if it finds something it adds a warning (I grep the output, because of the exit code 0 I mentioned). The real gate for the app's packages is Trivy on the image.

Push is a separate job and it receives the image as a file. In the sample from the brief the push job runs `docker build` again, so what gets pushed is a new build and not the image that was scanned. I do `docker save` on the scanned image, upload it as an artifact, and the push job does `docker load` and `docker push`. The other reason: the build and scan job runs on every PR and it runs a third-party scanner action, and this way it only has a read-only token. `packages: write` is only in the push job and that one only runs on main.

The deploy condition is the trickiest part of the file. The sample has `if: always() && (ref == main || inputs.redeploy_only)`. The thing is `always()` turns off the default "the jobs I need succeeded" check, so with that line deploy would run on main even if push failed. Mine is `!cancelled() && ref == main && not a PR && (needs.push.result == 'success' || inputs.redeploy_only)`. I do need a status function there, because on a redeploy the push job is skipped and a job that depends on a skipped job gets skipped too if you don't tell it otherwise.

workflow_dispatch has two inputs. `redeploy_only` skips everything and runs only deploy. `image_tag` says which image, and if it's empty it uses the HEAD commit of main. So it also works to roll back to an older image. `redeploy_only` is false by default because I think skipping the gates should be something you choose. The tag is passed to the script as an env var and not written with `${{ }}` inside the shell command, so whatever someone types in that box can't end up running as a command.

Caching: for NuGet, `actions/cache` on `~/.nuget/packages` with a key made from the hash of the csproj files. For Docker, buildx with `cache-from/cache-to: type=gha` and `mode=max`, so it also caches the build stage and not just the final one.

Image tags are the full commit SHA and nothing else. No `latest`. Deploy always says exactly which commit, and `/version` tells you what's running.

Pinning: `actions/*` use the major version tag. The third-party ones (docker/*, trivy-action) are pinned to the full commit SHA with the version in a comment. I did this because of trivy-action: in March 2026 its version tags were moved to a malicious commit that stole secrets from runners. A SHA can't be moved like that.

The sample in the brief uses checkout@v4, cache@v4 and so on. I checked what's current (checkout v7, setup-dotnet v6, cache v6, build-push v7) and used those.

`concurrency`: if I push again to a PR the old run is cancelled. On main they are not cancelled, they wait, so I never have two deploys at the same time.

### Runs

| What | Run | Result |
|---|---|---|
| First run on main, nothing cached | [#1](https://github.com/duayruiz/testing-project/actions/runs/47248332998) | Green on the first try, 3m 49s. format 37s, test 51s, dependency-scan 27s, image 2m 14s, push 22s, deploy 12s. The image.tar artifact is 89 MB |
| Second run on main, with cache | [#2](https://github.com/duayruiz/testing-project/actions/runs/47248955560) | Green, 2m 34s (before 3m 49s). image went from 2m 14s to 1m 05s and test from 51s to 29s. format (42s) and dependency-scan (25s) stayed about the same. In the logs run 1 says `Cache not found` in the three dotnet jobs and has 0 CACHED docker steps, run 2 says `Cache restored from key: nuget-Linux-403b...` and has 9 CACHED |
| PR with bad formatting | [PR #1](https://github.com/duayruiz/testing-project/pull/1), [run #3](https://github.com/duayruiz/testing-project/actions/runs/48649826956) | Red. format failed with exit code 2 (`error WHITESPACE` in Program.cs line 28). test and dependency-scan are green because they run in parallel. image, push and deploy skipped |
| PR with Newtonsoft.Json 9.0.1 | [PR #2](https://github.com/duayruiz/testing-project/pull/2), [run #4](https://github.com/duayruiz/testing-project/actions/runs/48649832827) | Red. format and test green. dependency-scan green but with the warning and the package in the summary. image failed in the Trivy step: `Total: 1 (HIGH: 1, CRITICAL: 0)`, CVE-2024-21907, exit code 1. No image.tar uploaded. push and deploy skipped |
| Manual redeploy | [run #5](https://github.com/duayruiz/testing-project/actions/runs/48649880618) | Green in 19s. Only deploy ran, the other five are skipped. It pulled the image of the HEAD of main (`09a5f70...`) and `/version` returned that SHA |
| Manual redeploy of an older tag | [run #6](https://github.com/duayruiz/testing-project/actions/runs/48650028851) | Green. I set `image_tag` to the first image (`bff853c...`), deploy pulled it and `/version` returned `bff853c...`. So rollback works |
| Run on main a week later | [#7](https://github.com/duayruiz/testing-project/actions/runs/48650301859) | Green. The apt layer was rebuilt because the date changed, `16 upgraded` |

I'm leaving both PRs open and not merged, they're only there to show the gates.

What I didn't test: a gate failing on a push directly to main. I didn't want to leave main red just for that. It goes through the same `needs` chain as the PRs, plus the `needs.push.result == 'success'` check in deploy.

## Part 4 - deploy

There's no real server, the deploy runs on the Actions runner itself and the container disappears when the job finishes. I still wrote the job as if the host was going to stay:

1. `docker pull` the tag first. If the tag doesn't exist it fails here, before touching what's running.
2. Save which image the current container is using (`docker inspect`), then `docker stop` and `docker rm` with `|| true` so it doesn't matter if there's a container or not.
3. `docker run -d --name orderservice --restart unless-stopped -p 8080:8080 -e APP_VERSION=$TAG`.
4. Call `/version` for up to 30s until it returns the tag, then call `/health`. If it never matches: print the container logs, fail the job and start the previous image again (if there was one).

On a GitHub runner there's never a previous container, so the stop/rm and the rollback don't really do anything there. To test those parts I ran the same commands on my machine with Colima:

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

A small thing: the first time, `docker tag orderservice:local $IMAGE:aaa111` failed with `invalid reference format`. It's zsh, `$IMAGE:a` is a modifier that converts the value into an absolute path. With `${IMAGE}:aaa111` it works. On the runner it's bash so it's not an issue there.

> what's the actual risk of docker run with no restart policy and no health-based rollback, and what's the smallest change that reduces it?

Without a restart policy, if the process crashes, or it's killed for memory, or the host or the Docker daemon restarts, the container stays down. Nothing starts it again until somebody notices.

Without a rollback based on health, the deploy removes the old container before knowing if the new one works. If the new image starts and dies, or starts but answers wrong, the old version is already gone. The pipeline is green and the service is down. And even when the deploy is good there are a few seconds with nothing running, because it's one container on one port.

The smallest change, which is what I did: `--restart unless-stopped`, and a check after `docker run` that fails the job and starts the previous image again. That covers a crash and a bad release. It doesn't cover a process that is alive but hung, because the restart policy only reacts when the container exits. For that you need something that acts on health checks, and that's the job of an orchestrator (last question of Part 5).

## Part 5 - written

**Format check, test, security scan in parallel?**

Yes, and that's how I set it up. I gain time, and I see all the failures in one run. If not, I fix the format, push, and only then find out the tests were failing too. The cost is that each job is a new VM, so checkout, setup-dotnet and restore are done three times and I use three times the runner minutes. Also a format error doesn't stop the tests from running any more.

The real risk is with the steps that have side effects. Anything that publishes has to wait for all of them with `needs`, if not you could push an image while the tests are still red. The image scan can't be in the parallel group because it needs the image built first, so it stays after the build in the image job.

**Where do secrets live? Blast radius of a leak into a log?**

There's only one secret, the `GITHUB_TOKEN` that Actions creates for each job. I don't use a PAT and there's nothing saved in the repo secrets. What it can do is defined in the workflow: `contents: read` by default, `packages: write` only in push, `packages: read` only in deploy. When the job ends it stops working.

If it ends up in a log: GitHub hides the exact value, but not if it gets base64 encoded or split, and in a public repo anyone can read the logs. With this token the damage is limited to the minutes the job is still running, and to this repo. The worst case is the token of the push job, somebody could push another image with the same tag that deploy is about to pull.

With a long-lived PAT like the `GHCR_TOKEN` in the sample it's much worse. It's valid until someone revokes it and it works for every package that user can write. Then you have to revoke it, rotate it and check what was pushed.

What I did to keep this small: read-only permissions by default, write only in the job that runs on main, third-party actions pinned to a SHA (an action runs with the job's token), no `pull_request_target`, and the dispatch input goes through env.

**--ignore-unfixed and a CVE that gets a fix next month**

The gap is that the scan only runs when someone pushes. The image deployed today is clean for the gate today. Next month the fix comes out, the CVE is not "unfixed" any more, and the image that's running would now be rejected by the gate. But nobody finds out, because nothing scans it again.

I already saw a small version of this. The frozen `aspnet:8.0` had six HIGH with a fix available and I only saw them because I built that day. And a week later it was 16 packages.

To close it I'd add a scheduled workflow (a nightly cron) that scans the image that's actually deployed, pulled from GHCR by its tag, with the same filter, and fails or opens an issue when it's not clean any more. Then a rebuild picks up the fix, my Dockerfile already does that with the apt layer and the date arg. Dependabot or Renovate for the base image and the NuGet packages covers the cases where the fix is a version bump. I'd also want a report of the unfixed HIGH and CRITICAL somewhere people look at, because today those 25 don't show up anywhere in a green run.

I haven't built the scheduled scan. It's the next thing I'd add.

**3 replicas behind a load balancer**

The smallest realistic step is to stop doing `docker run` on one machine. Either Docker Swarm or compose with `deploy.replicas: 3` and a reverse proxy in front (nginx, Traefik). Or if there's already Kubernetes, a Deployment with 3 replicas, a Service, and readiness and liveness probes on `/health`. In both cases the deploy step changes from stop/rm/run to "set the image tag and let the platform roll it out". That also gives you rolling updates and rollback based on health, instead of my shell version.

What I wouldn't try to solve in the Dockerfile is anything about how many copies run or how traffic gets to them. Number of replicas, load balancing, routing by health, rolling updates, TLS, config and secrets per environment, all of that is outside the image. What the image has to do is already done: it's stateless, listens on one port, gets its config from env vars, has `/health`, and doesn't run as root.

## Not done / would do next

- The scheduled re-scan of the deployed image.
- SBOM and signing the image (cosign) on push, and deploying by digest instead of by tag.
- Moving off .NET 8.
- A real deploy target. Deploying on the runner shows the commands work and that's all.
