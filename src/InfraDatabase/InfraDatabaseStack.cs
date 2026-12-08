using Amazon.CDK;
using Constructs;
using InfraDatabase.Config;
using InfraDatabase.Database;

namespace InfraDatabase
{
    /// <summary>
    /// Composes the payments database resources: a VPC with isolated subnets (no NAT gateway) and a
    /// PostgreSQL RDS instance placed in those subnets. Each part lives in its own class under <c>Database</c>.
    /// </summary>
    public class InfraDatabaseStack : Stack
    {
        internal InfraDatabaseStack(Construct scope, string id, IStackProps props = null) : base(scope, id, props)
        {
            var config = InfraConfig.From(Node);

            var network = new PaymentsNetwork(this, config);
            var database = new PaymentsDatabase(this, config, network.Vpc);
            var migrations = new MigrationAccess(this, config, database.Instance);
            var runner = new MigrationRunner(this, config, network.Vpc, database, migrations);
            var github = new GitHubAccess(this, runner);

            new CfnOutput(this, "VpcId", new CfnOutputProps { Value = network.Vpc.VpcId });
            new CfnOutput(this, "DbEndpoint", new CfnOutputProps { Value = database.Instance.DbInstanceEndpointAddress });
            new CfnOutput(this, "DbPort", new CfnOutputProps { Value = database.Instance.DbInstanceEndpointPort });
            new CfnOutput(this, "DbSecretArn", new CfnOutputProps { Value = database.Instance.Secret.SecretArn });
            new CfnOutput(this, "DbSecurityGroupId", new CfnOutputProps { Value = database.SecurityGroup.SecurityGroupId });
            new CfnOutput(this, "MigratorSecretArn", new CfnOutputProps { Value = migrations.MigratorSecret.SecretArn });
            new CfnOutput(this, "MigrationRunnerRoleArn", new CfnOutputProps { Value = migrations.Runner.RoleArn });
            new CfnOutput(this, "MigrationRunnerSecurityGroupId", new CfnOutputProps { Value = runner.RunnerSecurityGroup.SecurityGroupId });
            new CfnOutput(this, "MigrationProjectName", new CfnOutputProps { Value = runner.Project.ProjectName });
            new CfnOutput(this, "MigrationBootstrapProjectName", new CfnOutputProps { Value = runner.BootstrapProject.ProjectName });
            new CfnOutput(this, "MigrationSourceBucketName", new CfnOutputProps { Value = runner.SourceBucket.BucketName });
            new CfnOutput(this, "GitHubInfraDeployRoleArn", new CfnOutputProps { Value = github.DeployRole.RoleArn });
            new CfnOutput(this, "GitHubMigrationsDeployRoleArn", new CfnOutputProps { Value = github.MigrationsDeployRole.RoleArn });
        }
    }
}
