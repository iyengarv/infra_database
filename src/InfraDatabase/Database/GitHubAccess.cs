using System.Collections.Generic;
using Amazon.CDK;
using Amazon.CDK.AWS.IAM;
using Constructs;

namespace InfraDatabase.Database
{
    /// <summary>
    /// Lets GitHub Actions deploy without stored AWS keys. GitHub's OIDC provider issues each workflow a short-lived
    /// token, and these roles trust only the named repo and the main branch.
    /// <list type="bullet">
    /// <item><c>GitHubInfraDeployRole</c>: runs <c>cdk deploy</c> for this repo by assuming the CDK bootstrap roles.</item>
    /// <item><c>GitHubMigrationsDeployRole</c>: uploads the migration source and starts the migration CodeBuild project, for the payments_database repo.</item>
    /// </list>
    /// </summary>
    public sealed class GitHubAccess
    {
        private const string Issuer = "token.actions.githubusercontent.com";
        // Subject claims use GitHub's immutable form (owner and repo IDs), which this account's OIDC settings produce.
        // A plain repo-name subject would not match. The IDs also keep the trust valid if a repo is renamed.
        private const string InfraSubject = "repo:iyengarv@3663542/infra_database@1485205704";
        private const string MigrationsSubject = "repo:iyengarv@3663542/payments_database@1487651624";

        public GitHubAccess(Construct scope, MigrationRunner runner)
        {
            // The GitHub OIDC provider is account-wide and is owned by GitHubOidcStack. Reference it by ARN; this creates nothing.
            var provider = OpenIdConnectProvider.FromOpenIdConnectProviderArn(scope, "GitHubOidcProvider",
                $"arn:{Stack.Of(scope).Partition}:iam::{Stack.Of(scope).Account}:oidc-provider/{Issuer}");

            DeployRole = new Role(scope, "GitHubInfraDeployRole", new RoleProps
            {
                AssumedBy = Trust(provider, InfraSubject),
                Description = "Used by GitHub Actions in iyengarv/infra_database to run cdk deploy on main"
            });
            // cdk deploy assumes the bootstrap roles, which are named cdk-<qualifier>-*. Nothing else is granted here.
            DeployRole.AddToPrincipalPolicy(new PolicyStatement(new PolicyStatementProps
            {
                Sid = "AssumeCdkBootstrapRoles",
                Actions = new[] { "sts:AssumeRole" },
                Resources = new[] { $"arn:{Stack.Of(scope).Partition}:iam::{Stack.Of(scope).Account}:role/cdk-hnb659fds-*" }
            }));

            MigrationsDeployRole = new Role(scope, "GitHubMigrationsDeployRole", new RoleProps
            {
                AssumedBy = Trust(provider, MigrationsSubject),
                Description = "Used by GitHub Actions in iyengarv/payments_database to start the migration CodeBuild project on main"
            });
            MigrationsDeployRole.AddToPrincipalPolicy(new PolicyStatement(new PolicyStatementProps
            {
                Sid = "UploadMigrationSource",
                Actions = new[] { "s3:PutObject" },
                Resources = new[] { runner.SourceBucket.ArnForObjects(MigrationRunner.SourceKey) }
            }));
            MigrationsDeployRole.AddToPrincipalPolicy(new PolicyStatement(new PolicyStatementProps
            {
                Sid = "RunMigrationBuild",
                Actions = new[] { "codebuild:StartBuild", "codebuild:BatchGetBuilds" },
                Resources = new[] { runner.Project.ProjectArn, runner.BootstrapProject.ProjectArn }
            }));
        }

        public Role DeployRole { get; }

        public Role MigrationsDeployRole { get; }

        /// <summary>Trust for one repo, on main only. Pull requests and other branches get no AWS access.</summary>
        private static FederatedPrincipal Trust(IOpenIdConnectProvider provider, string subjectPrefix)
        {
            return new FederatedPrincipal(
                provider.OpenIdConnectProviderArn,
                new Dictionary<string, object>
                {
                    ["StringEquals"] = new Dictionary<string, string>
                    {
                        [$"{Issuer}:aud"] = "sts.amazonaws.com"
                    },
                    ["StringLike"] = new Dictionary<string, string>
                    {
                        [$"{Issuer}:sub"] = $"{subjectPrefix}:ref:refs/heads/main"
                    }
                },
                "sts:AssumeRoleWithWebIdentity");
        }
    }
}
