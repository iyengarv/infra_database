using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.RDS;
using Constructs;
using InfraDatabase.Config;

namespace InfraDatabase.Database
{
    /// <summary>
    /// The payments PostgreSQL database on a t4g.micro instance, placed in the isolated subnets and not publicly
    /// accessible. The master password is generated and stored in Secrets Manager.
    /// </summary>
    public sealed class PaymentsDatabase
    {
        public PaymentsDatabase(Construct scope, InfraConfig config, Vpc vpc)
        {
            SecurityGroup = new SecurityGroup(scope, "PaymentsDbSecurityGroup", new SecurityGroupProps
            {
                Vpc = vpc,
                Description = "Payments PostgreSQL database. Add ingress rules for consumers here.",
                AllowAllOutbound = false
            });

            Instance = new DatabaseInstance(scope, "PaymentsDatabase", new DatabaseInstanceProps
            {
                Engine = DatabaseInstanceEngine.Postgres(new PostgresInstanceEngineProps
                {
                    Version = PostgresEngineVersion.VER_18_3
                }),
                InstanceType = Amazon.CDK.AWS.EC2.InstanceType.Of(InstanceClass.BURSTABLE4_GRAVITON, InstanceSize.MICRO),
                Vpc = vpc,
                VpcSubnets = new SubnetSelection { SubnetType = SubnetType.PRIVATE_ISOLATED },
                SecurityGroups = new[] { SecurityGroup },
                InstanceIdentifier = config.InstanceIdentifier,
                DatabaseName = config.DatabaseName,
                Credentials = Credentials.FromGeneratedSecret("payments_admin"),
                AllocatedStorage = 20,
                StorageEncrypted = true,
                MultiAz = false,
                PubliclyAccessible = false,
                BackupRetention = Duration.Days(1),
                DeletionProtection = true,
                RemovalPolicy = RemovalPolicy.DESTROY
            });
        }

        public SecurityGroup SecurityGroup { get; }

        public DatabaseInstance Instance { get; }
    }
}
