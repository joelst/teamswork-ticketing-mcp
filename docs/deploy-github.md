# Deploy with GitHub Actions

`.github/workflows/deploy.yml` deploys the server to Azure Container Apps with the same steps as
`pipelines/azure-pipelines.yml`: build and test, the core resources, the container image, the app, and a smoke test. It
signs in to Azure without a stored password.

It is a template: nothing in it belongs to one organization, and it does nothing until you turn it on. Everything that
differs between deployments is a setting on GitHub, so you never edit the file.

## Set it up

You need Owner on the Azure resource group (or on the subscription, to create one), permission to register apps in
Entra, and a GitHub plan with environments for private repositories.

1. **Make a private repository** and put `deploy.yml` in its `.github/workflows` folder. That one file is enough: each run
   fetches the server's code from this repository. Keep it private, because the logs name your endpoint and Azure
   resources, and a public repository's logs are public.

2. **Register the server's app** with `infra/scripts/New-EntraAppRegistrations.ps1`, if you haven't yet
   ([Entra setup](setup-entra.md)).

3. **Create the resource group and the identity that deploys.** In PowerShell, signed in with `az login`:

   ```powershell
   $group = '<resource group>'
   az group create --name $group --location '<region>' --output none
   foreach ($p in 'App', 'ContainerRegistry', 'Insights', 'KeyVault', 'ManagedIdentity', 'OperationalInsights') {
       az provider register --namespace "Microsoft.$p" --wait
   }

   $appId = az ad app create --display-name taas-mcp-deploy --query appId --output tsv
   $principal = az ad sp create --id $appId --query id --output tsv
   $scope = az group show --name $group --query id --output tsv
   foreach ($role in 'Contributor', 'Role Based Access Control Administrator') {
       az role assignment create --assignee-object-id $principal --assignee-principal-type ServicePrincipal `
           --role $role --scope $scope --output none
   }
   "AZURE_CLIENT_ID = $appId"
   ```

   The second role is there because the core template lets the app pull its image and read the API key. You can
   [limit it](https://learn.microsoft.com/azure/role-based-access-control/delegate-role-assignments-portal) to assigning
   AcrPull and Key Vault Secrets User. Even so, this identity controls everything in the resource group, so give the
   server a group of its own.

4. **Create the GitHub environment** `taas-mcp` in the private repository (Settings, Environments). Under deployment
   branches allow only `main`: anyone who can push another branch could otherwise deploy an edited copy of the
   workflow. Add required reviewers if your plan has them for private repositories. Then add the
   [settings](#settings) as environment variables, and the Ticketing API key as the environment secret
   `TICKETING_API_KEY`.

5. **Turn it on, last.** Add the repository variable (not an environment one) `TAAS_DEPLOY_ENABLED` with the value `true`.
   GitHub creates an environment that a run names and that doesn't exist, without any rules, so the environment has to
   be there first.

6. **Run it once to learn its name.** Under Actions, choose **deploy**, then **Run workflow**. This run fails at *Sign in to
   Azure*, before anything is changed. That step's log has a line `subject claim - repo:...`. Copy the value
   exactly; repositories created since July 2026 have
   [numbers in it](https://learn.microsoft.com/entra/workload-id/workload-identities-github-immutable-subjects). Then let
   Azure trust it:

   ```powershell
   @{
       name      = 'github-deploy'
       issuer    = 'https://token.actions.githubusercontent.com'
       subject   = '<subject claim>'
       audiences = @('api://AzureADTokenExchange')
   } | ConvertTo-Json | Set-Content credential.json
   az ad app federated-credential create --id '<AZURE_CLIENT_ID>' --parameters credential.json
   ```

7. **Run it again.** It ends by checking that the new version answers and asks for a sign-in, and the run's summary shows the
   MCP endpoint. Now delete the secret `TICKETING_API_KEY`: the key is in Key Vault, and while the secret is there each
   run writes it back over a newer one.

## Take over a deployment you already have

Use its resource group, name prefix and environment name. With any other, the run creates a second instance beside it,
with a new address and an empty vault. `Deploy-TestInstance.ps1` calls the environment `test` unless told otherwise, and
this workflow `prod`.

**Each run sets every value**, so carry over all the settings you use: one left out goes back to its default. The table has
the name each one has in `Deploy-TestInstance.ps1`, which is also its name in `infra/tenant.local.json`. You don't need
`TICKETING_API_KEY`, because the vault already has the key. If the Azure DevOps pipeline deploys the same instance, turn
one of the two off.

## Settings

Variables on the environment `taas-mcp`:

| Variable | What it is | In `Deploy-TestInstance.ps1` |
| --- | --- | --- |
| `AZURE_CLIENT_ID` | **Required.** Application ID of the identity that deploys (step 3) | |
| `AZURE_TENANT_ID` | **Required.** Entra tenant | |
| `AZURE_SUBSCRIPTION_ID` | **Required.** Azure subscription | |
| `AZURE_RESOURCE_GROUP` | **Required.** An existing resource group. Its region is where everything goes | `ResourceGroup`, `Location` |
| `TAAS_ENTRA_CLIENT_ID` | **Required.** Application ID of the server's own app registration (step 2) | `EntraClientId` |
| `TAAS_EXTERNAL_EMAIL_DOMAINS` | **Required.** Email domains allowed for people outside the assignee list, such as `contoso.com`, or `*` for any | `ExternalEmailDomains` |
| `TAAS_ENTRA_TENANT_ID` | Tenant that issues the callers' tokens. Default: `AZURE_TENANT_ID` | |
| `TAAS_NAME_PREFIX` | Start of the resource names. Default: `taasmcp` | `NamePrefix` |
| `TAAS_ENVIRONMENT` | Next part of the resource names. Default: `prod` | `EnvironmentName` (default `test`) |
| `TAAS_TICKETING_REGION` | The help desk's region at the vendor: `US`, `EU` or `AUS`. Default: `US` | `TicketingRegion` |
| `TAAS_DEFAULT_TIME_ZONE_ID` | Default: `America/Chicago` | `DefaultTimeZoneId` |
| `TAAS_MIN_REPLICAS` | `1` keeps the server running, at a cost; `0` lets it stop when idle. Default: `0` | `MinReplicas` |
| `TAAS_PUBLIC_BASE_URL` | Your own domain, if the server has one | |
| `TAAS_SERVICE_ACCOUNT_ID` | Who changes by callers without a signed-in person are attributed to: Entra object ID | `ServiceAccountId` |
| `TAAS_SERVICE_ACCOUNT_NAME` | The same account's name | `ServiceAccountName` |
| `TAAS_SERVICE_ACCOUNT_EMAIL` | The same account's email | `ServiceAccountEmail` |
| `TAAS_ACCEPTED_CLIENT_APPLICATION_IDS` | Client apps that may call the server, separated by commas. Default: any | |
| `TAAS_BLOCKED_CLIENT_APPLICATION_IDS` | Client apps that may not | |

Variables on the repository:

| Variable | What it is |
| --- | --- |
| `TAAS_DEPLOY_ENABLED` | `true` turns the workflow on |
| `TAAS_SOURCE_REPOSITORY` | Where the code comes from, as `owner/name`: a public repository, or the one the workflow runs in. Default: `joelst/teamswork-ticketing-mcp` |

## Deploy, update and go back

**Run workflow** deploys the latest release. To deploy something else, give a tag, branch or commit as `ref`; an earlier
release goes back to it. The workflow needs a version after v0.2.0: until there is a newer release, give `main`.

A run stops before it deploys if a package in that version has a known vulnerability. Take a newer version then.

The container image keeps the .NET runtime it was built with, so run the workflow again after a .NET security release,
even when the server itself has no new version.

If a new version doesn't start, the run fails and the previous one keeps answering.
