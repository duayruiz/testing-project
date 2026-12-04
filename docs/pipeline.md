# Pipeline diagram

This is `.github/workflows/ci.yml`. Solid arrows are `needs:`. Red boxes can fail the run,
the grey one only reports.

```mermaid
flowchart TD
    trigger(["push to main / pull_request to main<br/>workflow_dispatch with redeploy_only = false"])
    manual(["workflow_dispatch<br/>redeploy_only = true"])

    format["<b>format</b><br/>dotnet format --verify-no-changes"]
    test["<b>test</b><br/>restore, build, test<br/>(NuGet cache)"]
    deps["<b>dependency-scan</b><br/>dotnet list package --vulnerable<br/>continue-on-error"]
    summary[/"job summary + warning"/]
    image["<b>image</b><br/>docker build (layer cache)<br/>Trivy HIGH,CRITICAL, fixed only<br/>save image.tar"]
    push["<b>push</b> (main only)<br/>load image.tar, push to GHCR<br/>packages: write"]
    deploy["<b>deploy</b> (main only)<br/>pull, replace container, check /version<br/>roll back if the check fails"]

    trigger --> format
    trigger --> test
    trigger --> deps
    deps -.-> summary

    format -->|needs| image
    test -->|needs| image
    image -->|needs| push
    push -->|"needs + result == success"| deploy
    manual -.->|"everything else skipped"| deploy

    classDef gate fill:#fde8e8,stroke:#c0392b,stroke-width:2px,color:#000
    classDef report fill:#eeeeee,stroke:#888888,stroke-dasharray: 5 5,color:#000
    class format,test,image,push,deploy gate
    class deps,summary report
```

## What stops what

| If this fails | What happens |
|---|---|
| format | image, push and deploy are skipped. test and dependency-scan still finish because they run in parallel. |
| test | same as format |
| dependency-scan | nothing. Run stays green, findings are in the job summary. |
| Trivy step in image | job fails, no image.tar is uploaded, push and deploy are skipped |
| push | deploy is skipped |
| deploy check | job fails. If there was a container running before, it is put back. |

On a pull request `push` and `deploy` never run, whatever the result of the other jobs.
