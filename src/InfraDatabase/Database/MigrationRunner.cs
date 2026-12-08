using System.Collections.Generic;
using Amazon.CDK;
using Amazon.CDK.AWS.CodeBuild;
using Amazon.CDK.AWS.ECR;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.S3;
using Constructs;
using InfraDatabase.Config;

namespace InfraDatabase.Database
{
    /// <summary>
    /// The CodeBuild projects that run database work inside the VPC, and the security group they use.
    /// <list type="bullet">
    /// <item><c>dev-payments-bootstrap</c>: creates the payments_migrator role and schema. The only project with the master password. The workflow runs it only when bootstrap/ changes.</item>
    /// <item><c>dev-payments-migrations</c>: runs Liquibase as payments_migrator. Has only the migrator password.</item>
    /// </list>
    /// Both can reach PostgreSQL on 5432 and nothing else, except HTTPS inside the VPC for VPC endpoints.
    /// The database security group accepts 5432 from this runner only.
    /// </summary>
    public sealed class MigrationRunner
    {
        public MigrationRunner(
            Construct scope,
            InfraConfig config,
            Vpc vpc,
            PaymentsDatabase database,
            MigrationAccess migrations)
        {
            RunnerSecurityGroup = new SecurityGroup(scope, "PaymentsMigrationRunnerSecurityGroup", new SecurityGroupProps
            {
                Vpc = vpc,
                Description = "Migration runner (CodeBuild) for the payments database",
                AllowAllOutbound = false
            });

            // Runner -> database
            RunnerSecurityGroup.AddEgressRule(database.SecurityGroup, Port.Tcp(5432), "PostgreSQL to payments database");
            database.SecurityGroup.AddIngressRule(RunnerSecurityGroup, Port.Tcp(5432), "PostgreSQL from migration runner");


            // Build source. Upload the zipped payments_database repo to this bucket at SourceKey before a build.
            SourceBucket = new Bucket(scope, "PaymentsMigrationSourceBucket", new BucketProps
            {
                Encryption = BucketEncryption.S3_MANAGED,
                BlockPublicAccess = BlockPublicAccess.BLOCK_ALL,
                EnforceSSL = true,
                Versioned = true,
                // Learning project: delete the bucket and its objects, all versions included, with the stack.
                AutoDeleteObjects = true,
                RemovalPolicy = RemovalPolicy.DESTROY
            });

            // S3 gateway endpoint: lets the runner download its source without a NAT gateway. Free.
            vpc.AddGatewayEndpoint("PaymentsMigrationS3Endpoint", new GatewayVpcEndpointOptions
            {
                Service = GatewayVpcEndpointAwsService.S3,
                Subnets = new[] { new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED } }
            });

            // Interface endpoints for the AWS APIs the runner calls. Each one is a private IP in the isolated subnets.
            // Only the runner's security group may reach them, on 443.
            EndpointSecurityGroup = new SecurityGroup(scope, "PaymentsVpcEndpointSecurityGroup", new SecurityGroupProps
            {
                Vpc = vpc,
                Description = "HTTPS endpoints for the payments migration runner",
                AllowAllOutbound = false
            });
            EndpointSecurityGroup.AddIngressRule(RunnerSecurityGroup, Port.Tcp(443), "HTTPS from migration runner");

            // Runner -> AWS over HTTPS, to exactly two destinations. The isolated subnets have no internet route:
            //   1. the interface endpoints (Secrets Manager, CloudWatch Logs, CodeBuild, ECR API, ECR Docker), by security group;
            //   2. the S3 gateway endpoint, which is reached through the regional S3 prefix list, not an IP range.
            // Nothing else on 443 is allowed, so the runner cannot reach the public internet.
            RunnerSecurityGroup.AddEgressRule(EndpointSecurityGroup, Port.Tcp(443), "HTTPS to VPC interface endpoints");
            var s3PrefixList = PrefixList.FromLookup(scope, "PaymentsS3PrefixList", new PrefixListLookupOptions
            {
                PrefixListName = $"com.amazonaws.{Stack.Of(scope).Region}.s3"
            });
            RunnerSecurityGroup.AddEgressRule(Peer.PrefixList(s3PrefixList.PrefixListId), Port.Tcp(443), "HTTPS to S3 gateway endpoint");

            var endpointSubnets = new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED };
            vpc.AddInterfaceEndpoint("PaymentsSecretsManagerEndpoint", new InterfaceVpcEndpointOptions
            {
                Service = InterfaceVpcEndpointAwsService.SECRETS_MANAGER,
                Subnets = endpointSubnets,
                SecurityGroups = new[] { EndpointSecurityGroup }
            });
            vpc.AddInterfaceEndpoint("PaymentsCloudWatchLogsEndpoint", new InterfaceVpcEndpointOptions
            {
                Service = InterfaceVpcEndpointAwsService.CLOUDWATCH_LOGS,
                Subnets = endpointSubnets,
                SecurityGroups = new[] { EndpointSecurityGroup }
            });
            vpc.AddInterfaceEndpoint("PaymentsCodeBuildEndpoint", new InterfaceVpcEndpointOptions
            {
                Service = InterfaceVpcEndpointAwsService.CODEBUILD,
                Subnets = endpointSubnets,
                SecurityGroups = new[] { EndpointSecurityGroup }
            });

            vpc.AddInterfaceEndpoint("PaymentsEcrApiEndpoint", new InterfaceVpcEndpointOptions
            {
                Service = InterfaceVpcEndpointAwsService.ECR,
                Subnets = endpointSubnets,
                SecurityGroups = new[] { EndpointSecurityGroup }
            });
            vpc.AddInterfaceEndpoint("PaymentsEcrDockerEndpoint", new InterfaceVpcEndpointOptions
            {
                Service = InterfaceVpcEndpointAwsService.ECR_DOCKER,
                Subnets = endpointSubnets,
                SecurityGroups = new[] { EndpointSecurityGroup }
            });

            // Private image repository for the runner image. Tags are immutable, so each tag always points at the
            // same image digest (SHA-256). A change to the image needs a new tag.
            RunnerRepository = new Repository(scope, "PaymentsMigrationRunnerRepository", new RepositoryProps
            {
                RepositoryName = $"{config.Environment}-payments-migration-runner",
                ImageTagMutability = TagMutability.IMMUTABLE,
                ImageScanOnPush = true,
                Encryption = RepositoryEncryption.AES_256,
                // Learning project: delete the images with the repository.
                EmptyOnDelete = true,
                RemovalPolicy = RemovalPolicy.DESTROY
            });

            // Bootstrap: the only project that gets the master password. Runs only when bootstrap/ changes.
            var bootstrapVariables = ConnectionVariables(database, config);
            bootstrapVariables["MASTER_PASSWORD"] = FromSecret(database.Instance.Secret.SecretArn);
            bootstrapVariables["MIGRATOR_PASSWORD"] = FromSecret(migrations.MigratorSecret.SecretArn);

            BootstrapProject = new Project(scope, "PaymentsBootstrapProject", new ProjectProps
            {
                // The log group for this project is /aws/codebuild/<ProjectName>, which matches the bootstrap role's log policy.
                ProjectName = $"{config.Environment}-payments-bootstrap",
                Description = "One-time bootstrap: creates the payments_migrator role and schema. Uses the master password.",
                Role = migrations.BootstrapRunner,
                Source = Source.S3(new S3SourceProps { Bucket = SourceBucket, Path = SourceKey }),
                Environment = RunnerEnvironment(),
                Vpc = vpc,
                SubnetSelection = new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED },
                SecurityGroups = new[] { RunnerSecurityGroup },
                EnvironmentVariables = bootstrapVariables,
                // The source zip is the payments_database repo, so paths below are relative to its root.
                BuildSpec = Spec(
                    new[] { "psql" },
                    new[]
                    {
                        "echo 'Bootstrap: payments_migrator role and payments schema'",
                        "PGPASSWORD=\"$MASTER_PASSWORD\" psql \"host=$DB_HOST port=$DB_PORT dbname=$DB_NAME user=payments_admin sslmode=verify-full sslrootcert=$CODEBUILD_SRC_DIR/certs/rds-global-bundle.pem\" -v ON_ERROR_STOP=1 -f bootstrap/001_create_payments_migrator.sql"
                    }),
                Timeout = Duration.Minutes(15)
            });

            // Liquibase: runs as payments_migrator with only the migrator password. Runs on every migration deploy.
            // Liquibase reads the password from LIQUIBASE_COMMAND_PASSWORD, so it never appears in the process arguments.
            var migrationVariables = ConnectionVariables(database, config);
            migrationVariables["LIQUIBASE_COMMAND_PASSWORD"] = FromSecret(migrations.MigratorSecret.SecretArn);

            Project = new Project(scope, "PaymentsMigrationProject", new ProjectProps
            {
                // The log group for this project is /aws/codebuild/<ProjectName>, which matches the migration role's log policy.
                ProjectName = $"{config.Environment}-payments-migrations",
                Description = "Runs Liquibase migrations for the payments database inside the VPC as payments_migrator",
                Role = migrations.Runner,
                Source = Source.S3(new S3SourceProps { Bucket = SourceBucket, Path = SourceKey }),
                Environment = RunnerEnvironment(),
                Vpc = vpc,
                SubnetSelection = new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED },
                SecurityGroups = new[] { RunnerSecurityGroup },
                EnvironmentVariables = migrationVariables,
                BuildSpec = Spec(
                    new[] { "liquibase" },
                    new[]
                    {
                        "echo 'Liquibase: applying changelog to the payments schema'",
                        "liquibase --url=\"jdbc:postgresql://$DB_HOST:$DB_PORT/$DB_NAME?sslmode=verify-full&sslrootcert=$CODEBUILD_SRC_DIR/certs/rds-global-bundle.pem\" --username=payments_migrator --changelog-file=changelog/db.changelog-master.yaml --default-schema-name=payments update"
                    }),
                Timeout = Duration.Minutes(30)
            });
        }

        /// <summary>Connection settings shared by both projects. Plain values; no passwords.</summary>
        private static Dictionary<string, IBuildEnvironmentVariable> ConnectionVariables(PaymentsDatabase database, InfraConfig config)
        {
            return new Dictionary<string, IBuildEnvironmentVariable>
            {
                ["DB_HOST"] = Plain(database.Instance.DbInstanceEndpointAddress),
                ["DB_PORT"] = Plain(database.Instance.DbInstanceEndpointPort),
                ["DB_NAME"] = Plain(config.DatabaseName)
            };
        }

        private static IBuildEnvironmentVariable Plain(string value)
        {
            return new BuildEnvironmentVariable { Type = BuildEnvironmentVariableType.PLAINTEXT, Value = value };
        }

        // Passwords come from Secrets Manager at build time. They are never stored in the project.
        private static IBuildEnvironmentVariable FromSecret(string secretArn)
        {
            return new BuildEnvironmentVariable { Type = BuildEnvironmentVariableType.SECRETS_MANAGER, Value = $"{secretArn}:password" };
        }

        private IBuildEnvironment RunnerEnvironment()
        {
            return new BuildEnvironment
            {
                // Runner image pushed to the private ECR repository. Bump RunnerImageTag with each image change.
                // Needs psql and Liquibase (with the PostgreSQL JDBC driver). The runner has no internet route,
                // so each project's pre_build check fails fast if its tool is missing.
                BuildImage = LinuxBuildImage.FromEcrRepository(RunnerRepository, RunnerImageTag),
                ComputeType = ComputeType.SMALL,
                Privileged = false
            };
        }

        /// <summary>buildspec with a pre_build check for each required tool, then the given build commands.</summary>
        private static BuildSpec Spec(string[] tools, string[] buildCommands)
        {
            // The RDS CA bundle is committed to payments_database, so the build fails fast if it is missing.
            // Connections use verify-full against this bundle, not require, which accepts any certificate.
            var preBuild = new List<string>
            {
                "test -f \"$CODEBUILD_SRC_DIR/certs/rds-global-bundle.pem\" || { echo 'RDS CA bundle is missing from the source'; exit 1; }"
            };
            foreach (var tool in tools)
            {
                preBuild.Add($"command -v {tool} >/dev/null || {{ echo '{tool} is not installed on this runner image'; exit 1; }}");
            }

            return BuildSpec.FromObjectToYaml(new Dictionary<string, object>
            {
                ["version"] = "0.2",
                ["phases"] = new Dictionary<string, object>
                {
                    ["pre_build"] = new Dictionary<string, object> { ["commands"] = preBuild.ToArray() },
                    ["build"] = new Dictionary<string, object> { ["commands"] = buildCommands }
                }
            });
        }

        /// <summary>Security group attached to the migration runner.</summary>
        public SecurityGroup RunnerSecurityGroup { get; }

        /// <summary>Security group on the VPC interface endpoints. Accepts 443 from the runner only.</summary>
        public SecurityGroup EndpointSecurityGroup { get; }

        /// <summary>Private ECR repository for the runner image.</summary>
        public Repository RunnerRepository { get; }

        /// <summary>Tag of the runner image in <see cref="RunnerRepository"/>. Tags are immutable, so bump this for each new image.</summary>
        public const string RunnerImageTag = "5.0.4-v1";

        /// <summary>CodeBuild project that creates the payments_migrator role and schema. Has the master password.</summary>
        public Project BootstrapProject { get; }

        /// <summary>CodeBuild project that runs the Liquibase migrations. Has only the migrator password.</summary>
        public Project Project { get; }

        /// <summary>Bucket holding the zipped payments_database source the projects build from.</summary>
        public Bucket SourceBucket { get; }

        /// <summary>Object key of the source zip inside <see cref="SourceBucket"/>.</summary>
        public const string SourceKey = "payments-database.zip";
    }
}
