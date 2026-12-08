# InfraDatabase

AWS CDK (C#) stack for the payments database:

- **VPC** with isolated subnets only (`SubnetType.PRIVATE_ISOLATED`, two Availability Zones, no NAT gateway, no internet route).
- **RDS for PostgreSQL 18.3** `payments-db` on a **db.t4g.micro** instance, in the isolated subnets, not publicly accessible, encrypted at rest, 1-day backups, deletion protection on.
- **Master credentials** generated and stored in AWS Secrets Manager (`payments_admin`).
- **Security group** for the database with no ingress rules. Add rules for each consumer.
- **Migrator secret** `PaymentsMigratorSecret`: the password for the `payments_migrator` PostgreSQL role, which runs schema migrations (see the `payments_database` repo).
- **Migration runner IAM role** `PaymentsMigrationRunnerRole`: assumed by a CodeBuild project in the VPC. It can read the master secret and the migrator secret, write build logs under `/aws/codebuild/<environment>-payments-migrations*`, and use VPC networking. - **Migration runner** `<environment>-payments-migrations`: a CodeBuild project in the isolated subnets, using `PaymentsMigrationRunnerRole`. It has its own security group, `PaymentsMigrationRunnerSecurityGroup`, which can reach the database on 5432. The database security group accepts 5432 from that runner only.
- **Source bucket** `PaymentsMigrationSourceBucket`: the runner builds from `payments-database.zip` in this bucket. Upload the zipped `payments_database` repo there before each build. The S3 gateway endpoint lets the runner reach it.

VPC endpoints: the isolated subnets have no internet route. The stack creates an S3 gateway endpoint and interface endpoints for Secrets Manager, CloudWatch Logs, and CodeBuild. The interface endpoints cost money per hour and accept 443 from the runner only.

Gaps before the runner can work in full:
- The buildspec is a placeholder. The bootstrap and Liquibase steps go in once the runner image is chosen. The standard CodeBuild image has no `psql` or Liquibase.

## Project layout

```
config/environments/
└── dev.json                      Settings for the dev environment

src/InfraDatabase/
├── Program.cs                    App entry point; applies tags and resolves account and region
├── InfraDatabaseStack.cs         Composes the resources and declares stack outputs
├── Config/
│   └── InfraConfig.cs            Loads and validates the environment file
└── Database/
    ├── PaymentsNetwork.cs        VPC with isolated subnets
    ├── PaymentsDatabase.cs       Security group and RDS PostgreSQL instance
    └── MigrationAccess.cs        Migrator secret and migration runner IAM role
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
| `databaseName`      | Database created inside the PostgreSQL instance       |
| `instanceIdentifier` | RDS instance identifier                              |
| `tags`               | Tags applied to every resource in the app             |

To add an environment, copy `dev.json` to `config/environments/<name>.json` and edit it, then deploy with `cdk deploy -c environment=<name>`.

Rules:

- A missing environment file is an error.
- `account` and `region` are optional. If they are left out, the CDK CLI uses `CDK_DEFAULT_ACCOUNT` / `CDK_DEFAULT_REGION` from your AWS profile.
- Every value is checked before synthesis, and the error names the key and the file it came from.

## Things to know

- The database is `RemovalPolicy.DESTROY` with deletion protection on. Deleting the stack fails while deletion protection is on. Turn it off first, then deleting the stack deletes the instance.
- Nothing outside the VPC can reach the database. Consumers must run inside the VPC, and the security group needs an ingress rule on port 5432 for each one.
- With no NAT gateway, resources in these subnets have no internet access. Use VPC endpoints for any AWS service they need, such as Secrets Manager.

## Useful commands

* `dotnet build src/InfraDatabase/InfraDatabase.csproj`  compile
* `cdk synth`  emit the CloudFormation template
* `cdk diff`   compare the stack with the deployed version
* `cdk deploy` deploy the stack
