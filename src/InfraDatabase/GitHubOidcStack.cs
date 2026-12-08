using Amazon.CDK;
using Amazon.CDK.AWS.IAM;
using Constructs;

namespace InfraDatabase
{
    /// <summary>
    /// The GitHub Actions OIDC provider for this account. An account can have only one provider per URL, and every
    /// repo's deploy roles trust it by ARN, so it lives in its own stack instead of a database stack. Deleting this
    /// stack deletes the provider, so delete the stacks that trust it first.
    /// </summary>
    public class GitHubOidcStack : Stack
    {
        internal GitHubOidcStack(Constructs.Construct scope, string id, IStackProps props = null) : base(scope, id, props)
        {
            // Thumbprint matches the provider already in the account, so importing it causes no change.
            var provider = new CfnOIDCProvider(this, "GitHubOidcProvider", new CfnOIDCProviderProps
            {
                Url = "https://token.actions.githubusercontent.com",
                ClientIdList = new[] { "sts.amazonaws.com" },
                ThumbprintList = new[] { "ab9d0263244dd0326eb67015705a667e79cfe998" }
            });
            provider.ApplyRemovalPolicy(RemovalPolicy.DESTROY);

            new CfnOutput(this, "GitHubOidcProviderArn", new CfnOutputProps { Value = provider.AttrArn });
        }
    }
}
