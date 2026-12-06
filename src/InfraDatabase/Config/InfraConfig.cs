using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Constructs;

namespace InfraDatabase.Config
{
    /// <summary>
    /// All settings for one environment, loaded from <c>config/environments/&lt;environment&gt;.json</c>.
    /// A value passed with <c>cdk deploy -c key=value</c> overrides the file; the built-in default applies
    /// when neither is set. Every value is validated before anything is synthesized.
    /// </summary>
    public sealed class InfraConfig
    {
        private static readonly Regex EnvironmentPattern = new Regex(@"^[a-z0-9-]{1,32}$", RegexOptions.Compiled);
        private static readonly Regex AccountPattern = new Regex(@"^\d{12}$", RegexOptions.Compiled);
        private static readonly Regex RegionPattern = new Regex(@"^[a-z]{2}(-[a-z]+)+-\d+$", RegexOptions.Compiled);
        private static readonly Regex CidrPattern = new Regex(@"^\d{1,3}(\.\d{1,3}){3}/(1[6-9]|2[0-8])$", RegexOptions.Compiled);
        private static readonly Regex DatabaseNamePattern = new Regex(@"^[a-z][a-z0-9_]{0,62}$", RegexOptions.Compiled);
        private static readonly Regex InstanceIdentifierPattern = new Regex(@"^[a-z][a-z0-9-]{0,62}$", RegexOptions.Compiled);

        // Characters AWS accepts in tag keys and values
        private static readonly Regex TagKeyPattern = new Regex(@"^[\p{L}\p{Z}\p{N}_.:/=+\-@]{1,128}$", RegexOptions.Compiled);
        private static readonly Regex TagValuePattern = new Regex(@"^[\p{L}\p{Z}\p{N}_.:/=+\-@]{0,256}$", RegexOptions.Compiled);
        private const int MaxTags = 50;

        private InfraConfig(
            string environment,
            string account,
            string region,
            IReadOnlyDictionary<string, string> tags,
            string vpcCidr,
            string databaseName,
            string instanceIdentifier)
        {
            Environment = environment;
            Account = account;
            Region = region;
            Tags = tags;
            VpcCidr = vpcCidr;
            DatabaseName = databaseName;
            InstanceIdentifier = instanceIdentifier;
        }

        /// <summary>Environment name (for example dev, staging, prod). Selects the environment file.</summary>
        public string Environment { get; }

        /// <summary>AWS account ID, or null to use the account from the AWS profile at deploy time.</summary>
        public string Account { get; }

        /// <summary>AWS region, or null to use the region from the AWS profile at deploy time.</summary>
        public string Region { get; }

        /// <summary>Tags applied to every resource in the app.</summary>
        public IReadOnlyDictionary<string, string> Tags { get; }

        /// <summary>CIDR block for the VPC that holds the database.</summary>
        public string VpcCidr { get; }

        /// <summary>Name of the database created inside the PostgreSQL instance.</summary>
        public string DatabaseName { get; }

        /// <summary>RDS instance identifier.</summary>
        public string InstanceIdentifier { get; }

        /// <summary>Reads and validates the configuration for the environment selected in the given construct's context.</summary>
        public static InfraConfig From(Node node)
        {
            if (node is null) throw new ArgumentNullException(nameof(node));

            var environment = ReadContext(node, "environment") ?? "dev";
            ValidateOrThrow(environment, EnvironmentPattern, "environment", "context");

            var file = LoadEnvironmentFile(node, environment);

            var account = ReadOptional(node, file, "account", AccountPattern);
            var region = ReadOptional(node, file, "region", RegionPattern);

            return new InfraConfig(
                environment: environment,
                account: account,
                region: region,
                tags: ReadTags(file),
                vpcCidr: Read(node, file, "vpcCidr", "10.20.0.0/16", CidrPattern),
                databaseName: Read(node, file, "databaseName", "payments", DatabaseNamePattern),
                instanceIdentifier: Read(node, file, "instanceIdentifier", "payments-db", InstanceIdentifierPattern));
        }

        /// <summary>Parsed contents of one environment file.</summary>
        private sealed class EnvironmentFile
        {
            public EnvironmentFile(string path, Dictionary<string, JsonElement> values)
            {
                Path = path;
                Values = values;
            }

            public string Path { get; }
            public Dictionary<string, JsonElement> Values { get; }
        }

        /// <summary>
        /// Loads <c>config/environments/&lt;environment&gt;.json</c>. The "configFile" context key can point at a
        /// different file. A missing file is an error, so an environment is never deployed with partial settings.
        /// </summary>
        private static EnvironmentFile LoadEnvironmentFile(Node node, string environment)
        {
            var path = ReadContext(node, "configFile");
            if (string.IsNullOrWhiteSpace(path))
            {
                path = Path.Combine(Directory.GetCurrentDirectory(), "config", "environments", $"{environment}.json");
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException(
                    $"No config file for environment '{environment}'. Expected '{path}'. Create it or pass -c configFile=<path>.", path);
            }

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException($"Config file '{path}' must contain a JSON object.");
                }

                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    values[property.Name] = property.Value.Clone();
                }

                return new EnvironmentFile(path, values);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Config file '{path}' is not valid JSON: {ex.Message}", ex);
            }
        }

        private static IReadOnlyDictionary<string, string> ReadTags(EnvironmentFile file)
        {
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!file.Values.TryGetValue("tags", out var element))
            {
                return tags;
            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException($"'tags' in '{file.Path}' must be an object of key/value pairs.");
            }

            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    throw new ArgumentException($"Tag '{property.Name}' in '{file.Path}' must have a string value.");
                }

                var key = property.Name;
                var value = property.Value.GetString() ?? string.Empty;

                if (!TagKeyPattern.IsMatch(key))
                {
                    throw new ArgumentException($"Tag key '{key}' in '{file.Path}' is invalid. It must be 1-128 characters and match {TagKeyPattern}.");
                }

                if (key.StartsWith("aws:", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException($"Tag key '{key}' in '{file.Path}' is invalid. Keys starting with 'aws:' are reserved.");
                }

                if (!TagValuePattern.IsMatch(value))
                {
                    throw new ArgumentException($"Value '{value}' for tag '{key}' in '{file.Path}' is invalid. It must be at most 256 characters and match {TagValuePattern}.");
                }

                tags[key] = value;
            }

            if (tags.Count > MaxTags)
            {
                throw new ArgumentException($"'{file.Path}' has {tags.Count} tags; AWS allows at most {MaxTags} per resource.");
            }

            return tags;
        }

        /// <summary>Returns the context value for a key, or null if it is not set or blank.</summary>
        private static string ReadContext(Node node, string key)
        {
            var value = node.TryGetContext(key)?.ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        /// <summary>
        /// Returns the value for a key: the context override first, then the environment file.
        /// Returns null if neither sets it.
        /// </summary>
        private static string ReadRaw(Node node, EnvironmentFile file, string key, out string source)
        {
            var fromContext = ReadContext(node, key);
            if (fromContext != null)
            {
                source = "CDK context";
                return fromContext;
            }

            source = file.Path;
            if (file.Values.TryGetValue(key, out var element))
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    throw new ArgumentException($"'{key}' in '{file.Path}' must be a string.");
                }

                var value = element.GetString();
                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }

            return null;
        }

        private static string ReadOptional(Node node, EnvironmentFile file, string key, Regex pattern)
        {
            var value = ReadRaw(node, file, key, out var source);
            if (value != null)
            {
                ValidateOrThrow(value, pattern, key, source);
            }

            return value;
        }

        private static string Read(Node node, EnvironmentFile file, string key, string defaultValue, Regex pattern)
        {
            var value = ReadRaw(node, file, key, out var source) ?? defaultValue;
            ValidateOrThrow(value, pattern, key, source);
            return value;
        }

        private static void ValidateOrThrow(string value, Regex pattern, string key, string source)
        {
            if (!pattern.IsMatch(value))
            {
                throw new ArgumentException($"'{key}' has invalid value '{value}' (from {source}). It must match {pattern}.");
            }
        }
    }
}
