# Deploy with GitHub Actions

`.github/workflows/deploy.yml` deploys the server to Azure Container Apps with the same steps as
`pipelines/azure-pipelines.yml`: build and test, the core resources, the container image, the app, and a smoke test. It
signs in to Azure without a stored password.

It is a template: nothing in it belongs to one organization, and it does nothing until you turn it on. Everything that
differs between deployments is a setting on GitHub, so you don't edit the file.

## If the server is already deployed

Read this before the setup below, which works for both.

- Use the same resource group, name prefix and environment name as now. With any other, the run creates a second instance
  beside it, with a new address and an empty vault. `Deploy-TestInstance.ps1` calls the environment `test` unless told
  otherwise, and this workflow `prod`.
- **Each run sets every value**, so carry over all the settings you use: one left out goes back to its default. The
  [table](#settings) has the name each one has in `Deploy-TestInstance.ps1` and `infra/tenant.local.json`.
- Leave out the secret `TICKETING_API_KEY`: the vault already has the key.
- If the Azure DevOps pipeline deploys the same instance, turn one of the two off.
- A custom domain bound to the container app isn't in the template, and a deployment
  [can remove it](https://github.com/microsoft/azure-container-apps/issues/957). Check it after a run. A domain on a proxy
  in front of the app isn't affected.

## Set it up

You need Owner on the Azure subscription (or on the resource group, if somebody with rights on the subscription registers
the resource providers in step 3), permission to register apps in Entra, and a GitHub plan with environments for private
repositories.

1. **Make a private repository** and put [`deploy.yml`](../.github/workflows/deploy.yml) in its `.github/workflows` folder.
   Keep its name. That one file is enough: each run fetches the server's code from this repository. The workflow refuses to run in a
   public repository, because its logs show your endpoint and settings to everyone.

   Protect `main` with a ruleset that requires a reviewed pull request, and give write access only to people who may
   deploy. Anyone with write access can start a run, and an edited workflow on `main` could do anything with the Azure
   sign-in.

2. **Register the server's app**, if you haven't yet: `infra/scripts/New-EntraAppRegistrations.ps1` in a clone of this
   repository ([Entra setup](setup-entra.md)). Note its application ID.

3. **Create the resource group and the identity that deploys.** In PowerShell 7.4 or later, signed in with `az login`:

   ```powershell
   & {
       $ErrorActionPreference = 'Stop'; $PSNativeCommandUseErrorActionPreference = $true   # stop at the first error
       $group = '<resource group>'
       az account set --subscription '<subscription>'
       az group create --name $group --location '<region>' --output none     # leave this line out if the group exists
       foreach ($p in 'App', 'ContainerRegistry', 'Insights', 'KeyVault', 'ManagedIdentity', 'OperationalInsights') {
           az provider register --namespace "Microsoft.$p" --wait
       }

       # The Azure CLI reuses an app of the same name, whoever owns it, so make sure there is none.
       $name = 'taas-mcp-deploy'
       if (az ad app list --display-name $name --query "[?displayName=='$name'].appId" --output tsv) {
           throw "There is already an app named $name. If an earlier try of yours made it, delete it and run this again."
       }
       $appId = az ad app create --display-name $name --query appId --output tsv
       $principal = az ad sp create --id $appId --query id --output tsv
       $scope = az group show --name $group --query id --output tsv
       foreach ($role in 'Contributor', 'Role Based Access Control Administrator') {
           az role assignment create --assignee-object-id $principal --assignee-principal-type ServicePrincipal `
               --role $role --scope $scope --output none
       }

       "AZURE_CLIENT_ID = $appId"
       az account show --query '{AZURE_TENANT_ID:tenantId, AZURE_SUBSCRIPTION_ID:id}' --output json
   }
   ```

   The second role is there because the core template lets the app pull its image and read the API key. You can
   [limit it](https://learn.microsoft.com/azure/role-based-access-control/delegate-role-assignments-portal) to assigning
   AcrPull and Key Vault Secrets User. Even so, this identity controls everything in the resource group, so give the
   server a group of its own.

4. **Create the GitHub environment** `taas-mcp` in the private repository (Settings, Environments). Under deployment
   branches allow only `main`. If your plan has required reviewers for private repositories, add them, turn on *Prevent
   self-review*, and turn off the bypass for administrators: then nobody deploys alone.

   Add the [settings](#settings) as variables of this environment, not of the repository or the organization, where more
   people can change them. For a first deployment, add the Ticketing API key as the environment secret
   `TICKETING_API_KEY`.

5. **Turn it on, last.** Add the repository variable (not an environment one) `TAAS_DEPLOY_ENABLED` with the value `true`.
   GitHub creates an environment that a run names and that doesn't exist, without any rules, so the environment has to
   be there first.

6. **Run it once to learn its name.** Under Actions, choose **deploy**, then **Run workflow**, and give the
   [version](#deploy-update-and-go-back). This run fails at *Sign in to Azure*, before anything is changed. That step's
   log has a line `subject claim - repo:...`. Copy the value exactly; repositories created since July 2026 have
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

7. **Run it again** with the same version. It ends by checking that the new version answers and asks for a sign-in, and the
   run's summary shows the MCP endpoint. Now delete the secret `TICKETING_API_KEY`: the key is in Key Vault, and while
   the secret is there each run writes it back over a newer one.

## Settings

Variables on the environment `taas-mcp`. For one that the environment lacks, GitHub uses the repository's or the
organization's variable of the same name, so a run stops at the start if there is one. It can't notice one that is added
while it runs or waits for an approval. A variable set on the environment always wins, so set the ones with a default too.

| Variable | What it is | In `Deploy-TestInstance.ps1` |
| --- | --- | --- |
| `AZURE_CLIENT_ID` | **Required.** Application ID of the identity that deploys (step 3) | |
| `AZURE_TENANT_ID` | **Required.** Entra tenant, of the subscription and of the people who use the server | |
| `AZURE_SUBSCRIPTION_ID` | **Required.** Azure subscription | |
| `AZURE_RESOURCE_GROUP` | **Required.** An existing resource group. Its region is where everything goes | `ResourceGroup`, `Location` |
| `TAAS_ENTRA_CLIENT_ID` | **Required.** Application ID of the server's own app registration, `taas-mcp-server` unless you named it otherwise (step 2) | `EntraClientId` |
| `TAAS_EXTERNAL_EMAIL_DOMAINS` | **Required.** Email domains allowed for people outside the assignee list, such as `contoso.com`, or `*` for any | `ExternalEmailDomains` |
| `TAAS_NAME_PREFIX` | Start of the resource names, 3 to 12 lowercase letters or digits, starting with a letter. Default: `taasmcp` | `NamePrefix` |
| `TAAS_ENVIRONMENT` | Next part of the resource names, 2 to 8 lowercase letters or digits. Default: `prod` | `EnvironmentName` (default `test`) |
| `TAAS_TICKETING_REGION` | The help desk's region at the vendor: `US`, `EU` or `AUS`. Default: `US` | `TicketingRegion` |
| `TAAS_DEFAULT_TIME_ZONE_ID` | Time zone by region and city, such as `Europe/Berlin`. Default: `America/Chicago` | `DefaultTimeZoneId` |
| `TAAS_MIN_REPLICAS` | `1` keeps the server running, at a cost; `0` lets it stop when idle. Default: `0` | `MinReplicas` |
| `TAAS_PUBLIC_BASE_URL` | The server's address at your own domain, if it has one, such as `https://mcp.contoso.com`. A deployment can [remove a domain](#if-the-server-is-already-deployed) bound to the app | |
| `TAAS_SERVICE_ACCOUNT_ID` | Who changes by callers without a signed-in person are attributed to: Entra object ID. Set all three of these or none | `ServiceAccountId` |
| `TAAS_SERVICE_ACCOUNT_NAME` | The same account's name | `ServiceAccountName` |
| `TAAS_SERVICE_ACCOUNT_EMAIL` | The same account's email | `ServiceAccountEmail` |
| `TAAS_ACCEPTED_CLIENT_APPLICATION_IDS` | Application IDs of the client apps that may call the server, separated by commas. Default: any | |
| `TAAS_BLOCKED_CLIENT_APPLICATION_IDS` | Those of client apps that may not | |

One variable on the repository:

| Variable | What it is |
| --- | --- |
| `TAAS_DEPLOY_ENABLED` | `true` turns the workflow on |

## Deploy, update and go back

**Run workflow** deploys the newest release, pre-releases included. To deploy something else, type a version: a release
tag, a commit, or `main`. It has to be on the main branch of this repository. An earlier release goes back to it. The
workflow needs a version after v0.2.0: until there is a newer release, type `main`.

You run this repository's code with your Azure sign-in. To deploy only what you have looked at, give the commit you
reviewed instead of leaving the version empty.

The container image keeps the .NET runtime it was built with, so run the workflow again after a .NET security release,
even when the server itself has no new version.

If a run warns that your `deploy.yml` isn't the one of the version being deployed, copy the newer file into your repository.

To change the API key, add the secret `TICKETING_API_KEY` again, run the workflow, and delete the secret.

To stop, delete the variable `TAAS_DEPLOY_ENABLED`. The server keeps running. To take away the workflow's access, delete
its app: `az ad app delete --id '<AZURE_CLIENT_ID>'`.

## If a run fails

- **Nothing runs, and both jobs are skipped:** `TAAS_DEPLOY_ENABLED` isn't `true`, or it is on the environment instead of the
  repository.
- **Refuse settings outside the environment:** delete the named variables or secret from the repository or the organization,
  and set them on the environment. If the organization needs its own, limit which repositories it is shared with.
- **`dotnet restore` reports a vulnerable package:** that version can't be deployed any more. Take a newer one.
- **Sign in to Azure:** the federated credential's subject must be exactly the one in the log.
- **Deploy the app, on the first run:** if the message is about the secret, `TICKETING_API_KEY` wasn't set. If it is about access
  to the registry or the vault, the new roles may need a few minutes: run it again.
- **Wait for the new revision:** the new version didn't start. The previous one, if there is one, keeps answering.

To run it again, start a new run or choose *Re-run all jobs*. After *Deploy* has failed, *Re-run failed jobs* stops at once,
because it would skip the checks of the first job.
