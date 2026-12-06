using Amazon.CDK.AWS.EC2;
using Constructs;
using InfraDatabase.Config;

namespace InfraDatabase.Database
{
    /// <summary>
    /// The VPC for the payments database. It has only isolated subnets: no internet route and no NAT gateway.
    /// RDS does not need outbound internet access, so none is provided.
    /// </summary>
    public sealed class PaymentsNetwork
    {
        public PaymentsNetwork(Construct scope, InfraConfig config)
        {
            Vpc = new Vpc(scope, "PaymentsVpc", new VpcProps
            {
                IpAddresses = IpAddresses.Cidr(config.VpcCidr),
                MaxAzs = 2,          // RDS subnet groups need subnets in at least two Availability Zones
                NatGateways = 0,
                SubnetConfiguration = new[]
                {
                    new SubnetConfiguration
                    {
                        Name = "isolated",
                        SubnetType = SubnetType.PRIVATE_ISOLATED,
                        CidrMask = 24
                    }
                }
            });
        }

        public Vpc Vpc { get; }
    }
}
