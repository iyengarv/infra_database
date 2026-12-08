using Amazon.CDK;
using InfraDatabase.Config;

namespace InfraDatabase
{
    sealed class Program
    {
        public static void Main(string[] args)
        {
            var app = new App();

            // Settings come from config/environments/<environment>.json (see InfraConfig).
            var config = InfraConfig.From(app.Node);

            // Tags apply to every resource in every stack of this app.
            foreach (var tag in config.Tags)
            {
                Tags.Of(app).Add(tag.Key, tag.Value);
            }

            // Account and region come from the environment file. If the file leaves them out, they fall back to
            // CDK_DEFAULT_ACCOUNT / CDK_DEFAULT_REGION, which the CDK CLI sets from the current AWS profile.
            // If neither is set, the stack is environment-agnostic.
            var account = config.Account ?? System.Environment.GetEnvironmentVariable("CDK_DEFAULT_ACCOUNT");
            var region = config.Region ?? System.Environment.GetEnvironmentVariable("CDK_DEFAULT_REGION");

            var props = new StackProps
            {
                // For more information, see https://docs.aws.amazon.com/cdk/latest/guide/environments.html
            };

            if (!string.IsNullOrEmpty(account) || !string.IsNullOrEmpty(region))
            {
                props.Env = new Amazon.CDK.Environment
                {
                    Account = account,
                    Region = region,
                };
            }

            var oidc = new GitHubOidcStack(app, "GitHubOidcStack", props);
            var database = new InfraDatabaseStack(app, "InfraDatabaseStack", props);
            // The deploy roles trust the provider by ARN, so deploy the provider first.
            database.AddStackDependency(oidc);
            app.Synth();
        }
    }
}
