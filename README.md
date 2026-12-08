# InfraDatabase

AWS CDK (C#) for the payments database, and the GitHub Actions identity that its repos deploy with. There are two stacks:

- **`GitHubOidcStack`**: the account's GitHub Actions OIDC provider. Every repo's deploy roles trust it. Deleting it deletes the provider, so delete the stacks that trust it first.
- **`InfraDatabaseStack`**: the network, the database, the migration runner, and the deploy roles for this repo and for `payments_database`.

## What InfraDatabaseStack creates

**Database**
- VPC with isolated subnets only (`PRIVATE_ISOLATED`), two Availability Zones, no NAT gateway, no internet route.
- RDS for PostgreSQL 18.3, `db.t4g.micro`, in the isolated subnets, not publicly accessible, encrypted at rest, 1-day backups, deletion protection on.
- Master user `payments_admin`, with a generated password in Secrets Manager (`DbSecretArn` output).
- Database security group: port 5432 is open only to the migration runner's security group.
- `PaymentsMigratorSecret`: the password for the `payments_migrator` role, which runs schema migrations.

**Migration runner** (two CodeBuild projects in the VPC, built from the `payments_database` source)
- `<env>-payments-bootstrap` (role `PaymentsBootstrapRunnerRole`): the only project with the master password. It creates the `payments_migrator` role and the `payments` schema. The workflow runs it only when `bootstrap/` changes.
- `<env>-payments-migrations` (role `PaymentsMigrationRunnerRole`): runs Liquibase as `payments_migrator`. It gets the migrator password from `LIQUIBASE_COMMAND_PASSWORD` and cannot read the master secret.
- Both use the runner image in the ECR repository `<env>-payments-migration-runner`. Tags are immutable and scanned on push. The current tag is `RunnerImageTag` in `MigrationRunner.cs`. The image is built from `payments_database/image/Dockerfile`: Liquibase 5.0.4, psql 16, and the PostgreSQL JDBC driver. It's pushed to ECR by hand. To change it, build and push a new tag, then bump `RunnerImageTag`.
- Source bucket `PaymentsMigrationSourceBucket`: the workflow uploads `payments-database.zip` here before each build. The bucket blocks public access, enforces SSL, and is versioned.

**Network for the runner**
- Runner security group egress: port 5432 to the database security group, and port 443 only to the VPC endpoint security group and to the S3 prefix list.
- VPC endpoints: an S3 gateway endpoint, and interface endpoints for Secrets Manager, CloudWatch Logs, CodeBuild, ECR API, and ECR Docker. Anything new that the runner needs from AWS needs an endpoint and a matching security group rule.

**Deploy roles (GitHub Actions, no stored keys)**
- `GitHubInfraDeployRole`: lets this repo's `main` branch run `cdk deploy`, through the CDK bootstrap roles.
- `GitHubMigrationsDeployRole`: lets `payments_database`'s `main` branch upload the source and start both runner projects.

## Deploy

On push to `main`, the workflow in `.github/workflows/deploy.yml` runs `cdk deploy --all -c environment=dev`. Run it locally with:

```bash
cdk deploy --all -c environment=dev
```

To deploy a single stack by itself, use `--exclusively`. Without it, CDK also deploys the stack's dependencies. `InfraDatabaseStack` depends on `GitHubOidcStack`:

```bash
cdk deploy InfraDatabaseStack --exclusively -c environment=dev
```

## Project layout

```
config/environments/
└── dev.json                          Settings for the dev environment

src/InfraDatabase/
├── Program.cs                        App entry point; creates both stacks and sets their dependency
├── GitHubOidcStack.cs                Account-wide GitHub OIDC provider (retained)
├── InfraDatabaseStack.cs             Composes the resources and declares stack outputs
├── Config/
│   └── InfraConfig.cs                Loads and validates the environment file
└── Database/
    ├── PaymentsNetwork.cs            VPC with isolated subnets
    ├── PaymentsDatabase.cs           Database security group and RDS PostgreSQL instance
    ├── MigrationAccess.cs            Migrator secret; bootstrap and migration runner roles
    ├── MigrationRunner.cs            Runner security group, endpoints, ECR, source bucket, both CodeBuild projects
    └── GitHubAccess.cs               GitHub deploy roles for this repo and payments_database
```

## Environments

Settings for an environment live in `config/environments/<environment>.json`. The `environment` context key selects the file and defaults to `dev`:

```json
{
  "account": "242172277996",
  "region": "us-east-2",
  "vpcCidr": "10.20.0.0/16",
  "databaseName": "payments",
  "instanceIdentifier": "payments-db",
  "tags": {
    "Project": "InfraDatabase",
    "ManagedBy": "CDK",
    "Environment": "dev"
  }
}
```

| Key                  | Used for                                              |
|----------------------|-------------------------------------------------------|
| `account`, `region`  | Target AWS account and region (optional)              |
| `vpcCidr`            | CIDR block of the VPC (/16 to /28)                    |
| `databaseName`       | Database created inside the PostgreSQL instance       |
| `instanceIdentifier` | RDS instance identifier                               |
| `tags`               | Tags applied to every resource in the app             |

Only `dev` exists today. A second environment needs its own AWS account. Set `account` and `region` in its file to that account. The stack names (`InfraDatabaseStack`, `GitHubOidcStack`) are fixed, so a second environment in the same account would change the dev stacks. Don't add one until it has its own account.

Rules:

- A missing environment file is an error.
- `account` and `region` are optional. If they are left out, the CDK CLI uses `CDK_DEFAULT_ACCOUNT` / `CDK_DEFAULT_REGION` from your AWS profile.
- Every value is checked before synthesis, and the error names the key and the file it came from.

## Things to know

- **Dev-only settings.** Backup retention (1 day) and deletion protection (on) are dev values. Review them before any prod deploy.
- **Deleting the stack deletes everything in it.** This is a learning project, so every resource is removed with its stack: the database, the migrator secret, the source bucket (with all its versions), and the runner images. Deletion protection on the database has to be turned off first. Secrets Manager keeps a deleted secret for a recovery window (7 to 30 days) before its name can be reused.
- **Tear down in this order:** `infra_messaging`, `infra_users`, then `infra_database`, then `GitHubOidcStack`. The OIDC provider is last, because every repo's deploy roles trust it. Deleting it first breaks the other stacks' deploys.
- **No internet access.** With no NAT gateway, resources in the isolated subnets reach AWS only through the endpoints listed above.
- **Nothing outside the VPC can reach the database.** Consumers must run inside the VPC, with a 5432 ingress rule on the database security group.
- **TLS.** The migration projects connect with `sslmode=verify-full` against the RDS CA bundle in `payments_database/certs/`.

## Useful commands

* `dotnet build src/InfraDatabase/InfraDatabase.csproj`  compile
* `cdk synth -c environment=dev`  emit the CloudFormation templates
* `cdk diff InfraDatabaseStack -c environment=dev`  compare the stack with the deployed version
* `cdk deploy --all -c environment=dev`  deploy both stacks
