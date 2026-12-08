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
    /// The CodeBuild project that runs database migrations inside the VPC, and the security group it uses.
    /// The runner can reach PostgreSQL on 5432 and nothing else, except HTTPS inside the VPC for VPC endpoints.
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

            // Runner -> AWS services over HTTPS. The isolated subnets have no internet route, so only VPC endpoints
            // (S3 gateway, Secrets Manager, CloudWatch Logs, CodeBuild) are reachable on 443.
            RunnerSecurityGroup.AddEgressRule(Peer.AnyIpv4(), Port.Tcp(443), "HTTPS to VPC endpoints");

            // Build source. Upload the zipped payments_database repo to this bucket at SourceKey before a build.
            SourceBucket = new Bucket(scope, "PaymentsMigrationSourceBucket", new BucketProps
            {
                Encryption = BucketEncryption.S3_MANAGED,
                BlockPublicAccess = BlockPublicAccess.BLOCK_ALL,
                EnforceSSL = true,
                Versioned = true,
                RemovalPolicy = RemovalPolicy.RETAIN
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
                RemovalPolicy = RemovalPolicy.RETAIN
            });

            Project = new Project(scope, "PaymentsMigrationProject", new ProjectProps
            {
                // The log group for this project is /aws/codebuild/<ProjectName>, which matches the role's log policy.
                ProjectName = $"{config.Environment}-payments-migrations",
                Description = "Runs bootstrap and Liquibase migrations for the payments database inside the VPC",
                Role = migrations.Runner,
                Source = Source.S3(new S3SourceProps
                {
                    Bucket = SourceBucket,
                    Path = SourceKey
                }),
                Environment = new BuildEnvironment
                {
                    // Runner image pushed to the private ECR repository. Bump RunnerImageTag with each image change.
                    BuildImage = LinuxBuildImage.FromEcrRepository(RunnerRepository, RunnerImageTag),
                    ComputeType = ComputeType.SMALL,
                    Privileged = false
                },
                Vpc = vpc,
                SubnetSelection = new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED },
                SecurityGroups = new[] { RunnerSecurityGroup },
                EnvironmentVariables = new Dictionary<string, IBuildEnvironmentVariable>
                {
                    ["DB_HOST"] = new BuildEnvironmentVariable
                    {
                        Type = BuildEnvironmentVariableType.PLAINTEXT,
                        Value = database.Instance.DbInstanceEndpointAddress
                    },
                    ["DB_PORT"] = new BuildEnvironmentVariable
                    {
                        Type = BuildEnvironmentVariableType.PLAINTEXT,
                        Value = database.Instance.DbInstanceEndpointPort
                    },
                    ["DB_NAME"] = new BuildEnvironmentVariable
                    {
                        Type = BuildEnvironmentVariableType.PLAINTEXT,
                        Value = config.DatabaseName
                    },
                    // Passwords come from Secrets Manager at build time. They are never stored in the project.
                    ["MASTER_PASSWORD"] = new BuildEnvironmentVariable
                    {
                        Type = BuildEnvironmentVariableType.SECRETS_MANAGER,
                        Value = $"{database.Instance.Secret.SecretArn}:password"
                    },
                    ["MIGRATOR_PASSWORD"] = new BuildEnvironmentVariable
                    {
                        Type = BuildEnvironmentVariableType.SECRETS_MANAGER,
                        Value = $"{migrations.MigratorSecret.SecretArn}:password"
                    }
                },
                // The source zip is the payments_database repo, so paths below are relative to its root.
                // Needs psql and Liquibase (with the PostgreSQL JDBC driver) on the runner image. The standard
                // CodeBuild image has neither, and the runner has no internet route, so the pre_build check fails
                // fast if a tool is missing.
                BuildSpec = BuildSpec.FromObjectToYaml(new Dictionary<string, object>
                {
                    ["version"] = "0.2",
                    ["phases"] = new Dictionary<string, object>
                    {
                        ["pre_build"] = new Dictionary<string, object>
                        {
                            ["commands"] = new[]
                            {
                                "command -v psql >/dev/null || { echo 'psql is not installed on this runner image'; exit 1; }",
                                "command -v liquibase >/dev/null || { echo 'liquibase is not installed on this runner image'; exit 1; }"
                            }
                        },
                        ["build"] = new Dictionary<string, object>
                        {
                            ["commands"] = new[]
                            {
                                // One-time per environment, idempotent. Connects as the master user.
                                "echo 'Bootstrap: payments_migrator role and payments schema'",
                                "PGPASSWORD=\"$MASTER_PASSWORD\" psql \"host=$DB_HOST port=$DB_PORT dbname=$DB_NAME user=payments_admin sslmode=require\" -v migrator_password=\"$MIGRATOR_PASSWORD\" -v ON_ERROR_STOP=1 -f bootstrap/001_create_payments_migrator.sql",
                                // Every migration after that runs as payments_migrator, never as the master user.
                                "echo 'Liquibase: applying changelog to the payments schema'",
                                "liquibase --url=\"jdbc:postgresql://$DB_HOST:$DB_PORT/$DB_NAME?sslmode=require\" --username=payments_migrator --password=\"$MIGRATOR_PASSWORD\" --changelog-file=changelog/db.changelog-master.yaml --default-schema-name=payments update"
                            }
                        }
                    }
                }),
                Timeout = Duration.Minutes(30)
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

        /// <summary>CodeBuild project that runs the migrations.</summary>
        public Project Project { get; }

        /// <summary>Bucket holding the zipped payments_database source the project builds from.</summary>
        public Bucket SourceBucket { get; }

        /// <summary>Object key of the source zip inside <see cref="SourceBucket"/>.</summary>
        public const string SourceKey = "payments-database.zip";
    }
}
