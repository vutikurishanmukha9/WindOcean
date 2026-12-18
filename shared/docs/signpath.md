# SignPath Foundation setup

## Apply

Apply as the repository maintainer. The Foundation reviews each project. Its signing program requires multi-factor authentication for GitHub and SignPath accounts and maintainer approval of every signing request. [SignPath Foundation application](https://signpath.org/apply) · [Eligibility and policy](https://signpath.org/terms)

| Application detail | Windocean Clean |
| --- | --- |
| Source code | [WindOcean on GitHub](https://github.com/vutikurishanmukha9/WindOcean) |
| Open-source license | [MIT](../../LICENSE) |
| Existing release | [Windocean Clean v0.2.1 for Windows 11 x64](https://github.com/vutikurishanmukha9/WindOcean/releases/tag/v0.2.1) |
| Artifact to sign | `Windocean.exe`, built on GitHub-hosted Windows runners from the tagged source |
| Description | A native, offline Windows storage analyzer that finds large files, attributes disk usage to installed applications, and compares scans. |
| Maintainer | [Shanmukh](https://github.com/vutikurishanmukha9) |

## Connect signing after approval

1. In SignPath, connect the project to the GitHub.com Trusted Build System for `vutikurishanmukha9/WindOcean`. If SignPath requests the GitHub App, grant access to the WindOcean repository. [SignPath GitHub setup](https://docs.signpath.io/trusted-build-systems/github)
2. Create an artifact configuration with the slug `windows-exe` using [the repository XML](../../.signpath/windows-exe.xml). Use the Foundation's production signing policy with manual approval. Give the CI token permission to submit requests for that policy.
3. Under GitHub Actions settings, create the repository secret `SIGNPATH_API_TOKEN` using the SignPath submitter token. Add the approved organization ID, project slug, and signing policy slug as repository variables `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, and `SIGNPATH_SIGNING_POLICY_SLUG`. [GitHub Actions settings](https://github.com/vutikurishanmukha9/WindOcean/settings/secrets/actions)
4. Push the next matching stable version tag. Open the signing request linked from the **Submit release for SignPath approval** step and approve it in SignPath. GitHub publishes the release after the signed executable passes Authenticode and timestamp checks and the desktop smoke test.
