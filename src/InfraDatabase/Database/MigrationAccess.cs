using Amazon.CDK;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.AWS.SecretsManager;
using Constructs;
using InfraDatabase.Config;

namespace InfraDatabase.Database
{
    /// <summary>
    /// Access for schema migrations: a password secret for the <c>payments_migrator</c> PostgreSQL role, and the
    /// IAM role that the migration runner assumes. The runner runs Liquibase inside the VPC. It reads the master
    /// secret once to create the migrator role, and reads the migrator secret for every migration after that.
    /// </summary>
    public sealed class MigrationAccess
    {
        public MigrationAccess(Construct scope, InfraConfig config, DatabaseInstance database)
        {
            MigratorSecret = new Secret(scope, "PaymentsMigratorSecret", new SecretProps
            {
                Description = "Password for the payments_migrator PostgreSQL role that runs schema migrations",
                GenerateSecretString = new SecretStringGenerator
                {
                    SecretStringTemplate = "{\"username\":\"payments_migrator\"}",
                    GenerateStringKey = "password",
                    ExcludePunctuation = true,
                    PasswordLength = 32
                },
                RemovalPolicy = RemovalPolicy.RETAIN
            });

            Runner = new Role(scope, "PaymentsMigrationRunnerRole", new RoleProps
            {
                AssumedBy = new ServicePrincipal("codebuild.amazonaws.com"),
                Description = "Runs payments database migrations (Liquibase) from inside the VPC"
            });

            // Master secret: only needed to run the one-time bootstrap that creates payments_migrator.
            database.Secret.GrantRead(Runner);
            MigratorSecret.GrantRead(Runner);

            Runner.AddToPrincipalPolicy(new PolicyStatement(new PolicyStatementProps
            {
                Sid = "WriteBuildLogs",
                Actions = new[] { "logs:CreateLogGroup", "logs:CreateLogStream", "logs:PutLogEvents" },
                Resources = new[]
                {
                    $"arn:{Stack.Of(scope).Partition}:logs:{Stack.Of(scope).Region}:{Stack.Of(scope).Account}:log-group:/aws/codebuild/{config.Environment}-payments-migrations*",
                    $"arn:{Stack.Of(scope).Partition}:logs:{Stack.Of(scope).Region}:{Stack.Of(scope).Account}:log-group:/aws/codebuild/{config.Environment}-payments-migrations*:*"
                }
            }));

            // Needed for a CodeBuild project attached to the VPC, so the runner can reach the isolated subnets.
            Runner.AddToPrincipalPolicy(new PolicyStatement(new PolicyStatementProps
            {
                Sid = "VpcNetworking",
                Actions = new[]
                {
                    "ec2:CreateNetworkInterface",
                    "ec2:DeleteNetworkInterface",
                    "ec2:DescribeNetworkInterfaces",
                    "ec2:DescribeDhcpOptions",
                    "ec2:DescribeSubnets",
                    "ec2:DescribeSecurityGroups",
                    "ec2:DescribeVpcs"
                },
                Resources = new[] { "*" }
            }));
        }

        /// <summary>Secret holding the payments_migrator password (keys: username, password).</summary>
        public Secret MigratorSecret { get; }

        /// <summary>IAM role the migration runner assumes.</summary>
        public Role Runner { get; }
    }
}
