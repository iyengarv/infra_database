using Amazon.CDK;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.AWS.SecretsManager;
using Constructs;
using InfraDatabase.Config;

namespace InfraDatabase.Database
{
    /// <summary>
    /// Access for schema migrations, split by what each job needs:
    /// <list type="bullet">
    /// <item><c>BootstrapRunner</c>: reads the master secret to create the <c>payments_migrator</c> role and schema. Used only by the bootstrap project.</item>
    /// <item><c>Runner</c>: reads only the migrator secret and runs Liquibase as <c>payments_migrator</c>. It never sees the master password.</item>
    /// </list>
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
                RemovalPolicy = RemovalPolicy.DESTROY
            });

            BootstrapRunner = new Role(scope, "PaymentsBootstrapRunnerRole", new RoleProps
            {
                AssumedBy = new ServicePrincipal("codebuild.amazonaws.com"),
                Description = "Creates the payments_migrator role and schema. Reads the master secret; used only for bootstrap."
            });
            database.Secret.GrantRead(BootstrapRunner);
            MigratorSecret.GrantRead(BootstrapRunner);
            AllowBuildLogsAndNetworking(scope, config, BootstrapRunner, "payments-bootstrap");

            Runner = new Role(scope, "PaymentsMigrationRunnerRole", new RoleProps
            {
                AssumedBy = new ServicePrincipal("codebuild.amazonaws.com"),
                Description = "Runs payments database migrations (Liquibase) from inside the VPC. Cannot read the master secret."
            });
            MigratorSecret.GrantRead(Runner);
            AllowBuildLogsAndNetworking(scope, config, Runner, "payments-migrations");
        }

        /// <summary>Grants a CodeBuild role its own project's log group and the VPC networking CodeBuild needs.</summary>
        private static void AllowBuildLogsAndNetworking(Construct scope, InfraConfig config, Role role, string projectSuffix)
        {
            var stack = Stack.Of(scope);
            var projectName = $"{config.Environment}-{projectSuffix}";

            role.AddToPrincipalPolicy(new PolicyStatement(new PolicyStatementProps
            {
                Sid = "WriteBuildLogs",
                Actions = new[] { "logs:CreateLogGroup", "logs:CreateLogStream", "logs:PutLogEvents" },
                Resources = new[]
                {
                    $"arn:{stack.Partition}:logs:{stack.Region}:{stack.Account}:log-group:/aws/codebuild/{projectName}",
                    $"arn:{stack.Partition}:logs:{stack.Region}:{stack.Account}:log-group:/aws/codebuild/{projectName}:*"
                }
            }));

            // Needed for a CodeBuild project attached to the VPC, so the build can reach the isolated subnets.
            role.AddToPrincipalPolicy(new PolicyStatement(new PolicyStatementProps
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

        /// <summary>IAM role for the bootstrap project. The only role that can read the master secret.</summary>
        public Role BootstrapRunner { get; }

        /// <summary>IAM role for the Liquibase migration project. Reads only the migrator secret.</summary>
        public Role Runner { get; }
    }
}
