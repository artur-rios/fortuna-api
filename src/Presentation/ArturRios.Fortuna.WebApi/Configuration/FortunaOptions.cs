using System.Globalization;
using System.Net;
using ArturRios.Fortuna.Data.Exports;
using ArturRios.Fortuna.Integration.Security;
using ArturRios.Fortuna.Shared.Billing;
using ArturRios.Fortuna.Shared.Exports;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Users;

namespace ArturRios.Fortuna.WebApi.Configuration;

public sealed record FortunaOptions
{
    public const int DefaultMetricsPort = 9464;

    /// <summary>HS256 needs a key of at least 256 bits.</summary>
    public const int MinimumAuthTokenSecretBytes = 32;

    /// <summary>Heimdall refuses a trusted caller key shorter than this many characters.</summary>
    public const int MinimumHeimdallCallerKeyLength = 32;

    /// <summary>The issuer of Fortuna's local-account tokens when <c>FORTUNA_LOCAL_TOKEN_ISSUER</c> is unset.</summary>
    public const string DefaultLocalTokenIssuer = "fortuna-local";

    public required string DataConnectionString { get; init; }
    public required string DataDatabaseType { get; init; }
    public required string StorageProvider { get; init; }
    public string? StoragePath { get; init; }
    public string? StorageS3Endpoint { get; init; }
    public string? StorageS3Bucket { get; init; }
    public string? StorageS3AccessKey { get; init; }
    public string? StorageS3SecretKey { get; init; }
    public required string LogDirectory { get; init; }
    public int JobQueueCapacity { get; init; }
    public int HealthJobMaximumPendingSeconds { get; init; }
    public int PageSizeMaximum { get; init; }
    public int ReportMaximumRangeDays { get; init; }
    public int ReportKeyLifetimeMinutes { get; init; }
    public int ProjectionMaximumHorizonDays { get; init; }
    public int ExportSynchronousThresholdRows { get; init; }
    public int ExportRetentionHours { get; init; }
    public int TransactionMaximumTags { get; init; }
    public int ExcelImportMaximumFileBytes { get; init; }
    public int PdfInvoiceImportMaximumFileBytes { get; init; }

    /// <summary>The largest personal-data archive an import accepts (<c>FORTUNA_ARCHIVE_IMPORT_MAX_BYTES</c>).</summary>
    public long ArchiveImportMaximumBytes { get; init; }

    /// <summary>
    ///     The most bytes an archive's data parts may inflate to (<c>FORTUNA_ARCHIVE_IMPORT_MAX_DATA_BYTES</c>).
    /// </summary>
    public long ArchiveImportMaximumDataBytes { get; init; }

    /// <summary>The most records an archive's restored parts may count (<c>FORTUNA_ARCHIVE_IMPORT_MAX_RECORDS</c>).</summary>
    public int ArchiveImportMaximumRecords { get; init; }

    public int UploadMaximumBytes { get; init; }
    public IReadOnlyCollection<string> UploadAllowedContentTypes { get; init; } = [];
    public bool RunMigrations { get; init; }

    public required string AuthTokenIssuer { get; init; }
    public required string AuthTokenAudience { get; init; }
    public double AuthTokenExpirationInSeconds { get; init; }

    /// <summary>
    /// The variables that held the secret Heimdall signed its HS256 tokens with before it moved to ES256.
    /// Fortuna no longer reads them, and Heimdall's HS256 tokens are refused.
    /// </summary>
    public static readonly IReadOnlyList<string> RetiredVariables =
        ["FORTUNA_AUTH_TOKEN_SECRET", "FORTUNA_AUTH_TOKEN_SECRET_PREVIOUS"];

    /// <summary>
    /// The <see cref="RetiredVariables" /> still set, so that start-up can say they can go. Only their names
    /// are kept, never their values.
    /// </summary>
    public IReadOnlyCollection<string> RetiredVariablesSet { get; init; } = [];

    /// <summary>Where Heimdall publishes its ES256 verification keys (<c>FORTUNA_HEIMDALL_JWKS_URL</c>).</summary>
    public required Uri HeimdallJwksUri { get; init; }

    /// <summary>The HS256 secret Fortuna signs its local-account tokens with. It never leaves Fortuna.</summary>
    public required string LocalTokenSecret { get; init; }

    /// <summary>The issuer of Fortuna's local-account tokens, distinct from Heimdall's.</summary>
    public required string LocalTokenIssuer { get; init; }

    public string? DefaultDisplayCurrency { get; init; }
    public required string Locale { get; init; }
    public bool LocalAuthEnabled { get; init; }
    public int LocalAuthRecoveryCodeCount { get; init; }
    public required string ConsentExternalDataProcessingVersion { get; init; }
    public required Uri HeimdallBaseUri { get; init; }
    public Guid HeimdallScopeId { get; init; }

    /// <summary>
    /// One of Heimdall's <c>HEIMDALL_TRUSTED_CALLER_KEYS</c>. When set, each request to Heimdall
    /// names the end user's address so Heimdall rate-limits per user instead of per Fortuna
    /// instance. Unset, the feature is off.
    /// </summary>
    public string? HeimdallCallerKey { get; init; }
    public string? PluggyClientId { get; init; }
    public string? PluggyClientSecret { get; init; }
    public Uri? PluggyBaseUri { get; init; }
    public Uri? RatesSourceBaseUri { get; init; }
    public string? RatesSyncCron { get; init; }
    public IReadOnlyCollection<string> RatesCurrencies { get; init; } = [];
    public decimal ReconciliationAmountTolerance { get; init; }
    public int ReconciliationDateToleranceDays { get; init; }
    public int MetricsPort { get; init; } = DefaultMetricsPort;

    /// <summary>The payment settings; payments are off unless <c>FORTUNA_PAYMENTS_ENABLED</c> is true.</summary>
    public BillingOptions Billing { get; init; } = BillingOptions.Disabled;

    /// <summary>The local copy settings; sync is off unless <c>FORTUNA_SYNC_ENABLED</c> is true.</summary>
    public SyncOptions Sync { get; init; } = SyncOptions.Disabled;

    /// <summary>
    /// Reverse-proxy networks whose <c>X-Forwarded-For</c>/<c>X-Forwarded-Proto</c> headers are
    /// trusted, so rate limiting and logs see the real client instead of the proxy.
    /// </summary>
    public IReadOnlyCollection<IPNetwork> ForwardedKnownNetworks { get; init; } = [];

    /// <summary>Individual reverse-proxy addresses whose forwarded headers are trusted.</summary>
    public IReadOnlyCollection<IPAddress> ForwardedKnownProxies { get; init; } = [];

    /// <summary>
    /// Whether Cloudflare is in front of the trusted proxy (<c>FORTUNA_CLOUDFLARE_PROXIED</c>): the caller is then the
    /// visitor Cloudflare reports, the <c>X-Forwarded-For</c> entry before Cloudflare's own address, rather than the
    /// edge address unrelated visitors share. See <see cref="Security.ForwardedHeadersSetup" />.
    /// </summary>
    public bool BehindCloudflare { get; init; }

    /// <summary>
    /// The ports Kestrel serves the API on, read from <c>ASPNETCORE_HTTP_PORTS</c> and
    /// <c>ASPNETCORE_HTTPS_PORTS</c> only to check they do not collide with the metrics port.
    /// </summary>
    public IReadOnlyCollection<int> ApiPorts { get; init; } = [];

    /// <summary>
    /// Reads every setting, then validates the result, and returns all problems at once so a
    /// misconfigured deployment can be fixed in one pass.
    /// </summary>
    public static FortunaOptionsParseResult Parse(Func<string, string?> read)
    {
        var settings = new SettingsReader(read);
        var paymentsEnabled = settings.Boolean("FORTUNA_PAYMENTS_ENABLED", false);
        var syncEnabled = settings.Boolean("FORTUNA_SYNC_ENABLED", false);
        var options = new FortunaOptions
        {
            DataConnectionString = settings.Text("FORTUNA_DATA_CONNECTIONSTRING"),
            DataDatabaseType = settings.Text("FORTUNA_DATA_DATABASETYPE"),
            StorageProvider = settings.Text("FORTUNA_STORAGE_PROVIDER"),
            StoragePath = settings.OptionalText("FORTUNA_STORAGE_PATH"),
            StorageS3Endpoint = settings.OptionalText("FORTUNA_STORAGE_S3_ENDPOINT"),
            StorageS3Bucket = settings.OptionalText("FORTUNA_STORAGE_S3_BUCKET"),
            StorageS3AccessKey = settings.OptionalText("FORTUNA_STORAGE_S3_ACCESS_KEY"),
            StorageS3SecretKey = settings.OptionalText("FORTUNA_STORAGE_S3_SECRET_KEY"),
            LogDirectory = settings.Text("FORTUNA_LOG_DIRECTORY"),
            JobQueueCapacity = settings.PositiveInteger("FORTUNA_JOB_QUEUE_CAPACITY", 256),
            HealthJobMaximumPendingSeconds = settings.PositiveInteger("FORTUNA_HEALTH_JOB_MAX_PENDING_SECONDS", 300),
            PageSizeMaximum = settings.PositiveInteger("FORTUNA_PAGE_SIZE_MAX", 100),
            ReportMaximumRangeDays = settings.PositiveInteger("FORTUNA_REPORT_MAX_RANGE_DAYS", 366),
            ReportKeyLifetimeMinutes = settings.PositiveInteger("FORTUNA_REPORT_KEY_TTL_MINUTES", 15),
            ProjectionMaximumHorizonDays = settings.PositiveInteger("FORTUNA_PROJECTION_MAX_HORIZON_DAYS", 366),
            ExportSynchronousThresholdRows = settings.PositiveInteger("FORTUNA_EXPORT_SYNC_THRESHOLD_ROWS", 1000),
            ExportRetentionHours = settings.PositiveInteger("FORTUNA_EXPORT_RETENTION_HOURS", 24),
            TransactionMaximumTags = settings.PositiveInteger("FORTUNA_TRANSACTION_MAX_TAGS", 50),
            ExcelImportMaximumFileBytes = settings.PositiveInteger(
                "FORTUNA_EXCEL_IMPORT_MAX_BYTES",
                10 * 1024 * 1024),
            PdfInvoiceImportMaximumFileBytes = settings.PositiveInteger(
                "FORTUNA_PDF_IMPORT_MAX_BYTES",
                20 * 1024 * 1024),
            ArchiveImportMaximumBytes = settings.PositiveLong(
                "FORTUNA_ARCHIVE_IMPORT_MAX_BYTES",
                ArchiveImportOptions.DefaultMaximumBytes),
            ArchiveImportMaximumDataBytes = settings.PositiveLong(
                "FORTUNA_ARCHIVE_IMPORT_MAX_DATA_BYTES",
                ArchiveReadLimits.DefaultMaximumDataBytes),
            ArchiveImportMaximumRecords = settings.PositiveInteger(
                "FORTUNA_ARCHIVE_IMPORT_MAX_RECORDS",
                ArchiveReadLimits.DefaultMaximumRecords),
            UploadMaximumBytes = settings.PositiveInteger("FORTUNA_UPLOAD_MAX_BYTES", 10 * 1024 * 1024),
            UploadAllowedContentTypes = settings.ContentTypes("FORTUNA_UPLOAD_ALLOWED_CONTENT_TYPES"),
            RunMigrations = settings.Boolean("FORTUNA_RUN_MIGRATIONS", false),
            RetiredVariablesSet = RetiredVariables.Where(settings.IsSet).ToList(),
            AuthTokenIssuer = settings.Text("FORTUNA_AUTH_TOKEN_ISSUER"),
            AuthTokenAudience = settings.Text("FORTUNA_AUTH_TOKEN_AUDIENCE"),
            AuthTokenExpirationInSeconds = settings.PositiveNumber("FORTUNA_AUTH_TOKEN_EXPIRATION_IN_SECONDS", 3600),
            HeimdallJwksUri = settings.RequiredHttpUri("FORTUNA_HEIMDALL_JWKS_URL"),
            LocalTokenSecret = settings.Text("FORTUNA_LOCAL_TOKEN_SECRET"),
            LocalTokenIssuer = settings.OptionalTrimmed("FORTUNA_LOCAL_TOKEN_ISSUER") ?? DefaultLocalTokenIssuer,
            DefaultDisplayCurrency = settings.CurrencyCode("FORTUNA_DEFAULT_DISPLAY_CURRENCY"),
            Locale = settings.SpecificLocale("FORTUNA_LOCALE"),
            LocalAuthEnabled = settings.Boolean("FORTUNA_LOCAL_AUTH_ENABLED", false),
            LocalAuthRecoveryCodeCount = settings.PositiveInteger("FORTUNA_LOCAL_AUTH_RECOVERY_CODE_COUNT", 10),
            ConsentExternalDataProcessingVersion =
                settings.OptionalTrimmed("FORTUNA_CONSENT_EXTERNAL_PROCESSING_VERSION") ?? "1.0",
            HeimdallBaseUri = settings.RequiredHeimdallBaseUri("FORTUNA_HEIMDALL_BASE_URL"),
            HeimdallScopeId = settings.RequiredGuid("FORTUNA_HEIMDALL_SCOPE_ID"),
            HeimdallCallerKey = settings.OptionalText("FORTUNA_HEIMDALL_CALLER_KEY"),
            PluggyClientId = settings.OptionalText("FORTUNA_PLUGGY_CLIENT_ID"),
            PluggyClientSecret = settings.OptionalText("FORTUNA_PLUGGY_CLIENT_SECRET"),
            PluggyBaseUri = settings.OptionalAbsoluteUri("FORTUNA_PLUGGY_BASE_URL"),
            RatesSourceBaseUri = settings.OptionalAbsoluteUri("FORTUNA_RATES_SOURCE_BASE_URL"),
            RatesSyncCron = settings.OptionalText("FORTUNA_RATES_SYNC_CRON"),
            RatesCurrencies = settings.CurrencyCodes("FORTUNA_RATES_CURRENCIES"),
            ReconciliationAmountTolerance = settings.NonNegativeDecimal(
                "FORTUNA_RECONCILIATION_AMOUNT_TOLERANCE",
                0.01m),
            ReconciliationDateToleranceDays = settings.NonNegativeInteger(
                "FORTUNA_RECONCILIATION_DATE_TOLERANCE_DAYS",
                1),
            MetricsPort = settings.Port("FORTUNA_METRICS_PORT", DefaultMetricsPort),
            ForwardedKnownNetworks = settings.Networks("FORTUNA_FORWARDED_KNOWN_NETWORKS"),
            ForwardedKnownProxies = settings.Addresses("FORTUNA_FORWARDED_KNOWN_PROXIES"),
            BehindCloudflare = settings.Boolean("FORTUNA_CLOUDFLARE_PROXIED", false),
            Billing = new BillingOptions(
                paymentsEnabled,
                // Like Hermes', the retention settings are read only with payments on: off, nothing ends.
                paymentsEnabled
                    ? settings.PositiveInteger("FORTUNA_SUBSCRIPTION_RETENTION_DAYS", BillingOptions.DefaultRetentionDays)
                    : BillingOptions.DefaultRetentionDays,
                paymentsEnabled
                    ? settings.PositiveInteger("FORTUNA_SUBSCRIPTION_WARNING_DAYS", BillingOptions.DefaultWarningDays)
                    : BillingOptions.DefaultWarningDays,
                paymentsEnabled ? settings.OptionalAbsoluteUri("FORTUNA_HERMES_BASE_URL") : null,
                paymentsEnabled ? settings.OptionalText("FORTUNA_HERMES_API_KEY") : null),
            Sync = new SyncOptions(
                syncEnabled,
                // The day counts are read only with sync on: off, no journal is kept.
                syncEnabled
                    ? settings.PositiveInteger("FORTUNA_SYNC_TOMBSTONE_DAYS", SyncOptions.DefaultTombstoneDays)
                    : SyncOptions.DefaultTombstoneDays,
                syncEnabled
                    ? settings.PositiveInteger("FORTUNA_SYNC_RECEIPT_DAYS", SyncOptions.DefaultReceiptDays)
                    : SyncOptions.DefaultReceiptDays),
            ApiPorts = settings.PortList("ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS")
        };

        var validation = new FortunaOptionsValidator().Validate(options);
        var errors = settings.Errors
            .Concat(validation.Errors.Select(failure => failure.ErrorMessage))
            .Concat(SecretHashing.StartupError(read) is { } hashingError ? [hashingError] : [])
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new FortunaOptionsParseResult(options, errors);
    }

    /// <summary>Parses and validates, throwing one exception that lists every problem.</summary>
    public static FortunaOptions From(Func<string, string?> read)
    {
        var result = Parse(read);

        return result.IsValid
            ? result.Options
            : throw new FortunaConfigurationException(result.Errors);
    }

    /// <summary>
    /// Converts raw environment values, recording a message for each one that cannot be
    /// converted and substituting the default so the remaining settings are still checked.
    /// </summary>
    private sealed class SettingsReader(Func<string, string?> read)
    {
        private readonly List<string> errors = [];

        public IReadOnlyList<string> Errors => errors;

        // Text values are kept verbatim (a secret's surrounding whitespace is part of the key);
        // structured values are trimmed before they are converted.
        public string Text(string key) => read(key) ?? string.Empty;

        public string? OptionalText(string key)
        {
            var value = read(key);

            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        public string? OptionalTrimmed(string key) => OptionalText(key)?.Trim();

        public bool IsSet(string key) => OptionalText(key) is not null;

        public int PositiveInteger(string key, int fallback) =>
            Convert(key, fallback, value =>
                int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                    ? parsed
                    : null,
                ConfigurationMessages.PositiveInteger(key));

        public long PositiveLong(string key, long fallback) =>
            Convert(key, fallback, value =>
                long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                    ? parsed
                    : (long?)null,
                ConfigurationMessages.PositiveInteger(key));

        public int NonNegativeInteger(string key, int fallback) =>
            Convert(key, fallback, value =>
                int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
                    ? parsed
                    : null,
                ConfigurationMessages.NonNegativeInteger(key));

        public int Port(string key, int fallback) =>
            Convert(key, fallback, value =>
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
                parsed <= IPEndPoint.MaxPort
                    ? parsed
                    : null,
                ConfigurationMessages.Port(key));

        public double PositiveNumber(string key, double fallback) =>
            Convert(key, fallback, value =>
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                double.IsFinite(parsed) && parsed > 0
                    ? parsed
                    : null,
                ConfigurationMessages.PositiveNumber(key));

        public decimal NonNegativeDecimal(string key, decimal fallback) =>
            Convert(key, fallback, value =>
                decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) &&
                parsed >= 0
                    ? parsed
                    : null,
                ConfigurationMessages.NonNegativeDecimal(key));

        public bool Boolean(string key, bool fallback) =>
            Convert(key, fallback, value => bool.TryParse(value, out var parsed) ? parsed : null,
                ConfigurationMessages.Boolean(key));

        public string? CurrencyCode(string key)
        {
            var value = OptionalTrimmed(key);
            if (value is null)
            {
                return null;
            }

            var code = value.ToUpperInvariant();
            if (IsCurrencyCode(code))
            {
                return code;
            }

            errors.Add(ConfigurationMessages.CurrencyCode(key));

            return null;
        }

        public IReadOnlyCollection<string> CurrencyCodes(string key)
        {
            var value = OptionalTrimmed(key);
            if (value is null)
            {
                return [];
            }

            var codes = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(code => code.ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (codes.All(IsCurrencyCode))
            {
                return codes;
            }

            errors.Add(ConfigurationMessages.CurrencyCodes(key));

            return [];
        }

        public IReadOnlyCollection<string> ContentTypes(string key)
        {
            var source = OptionalTrimmed(key) ?? "application/pdf,image/jpeg,image/png";
            var values = source.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(contentType => contentType.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (values.Length > 0 && values.All(contentType =>
                    contentType.Contains('/', StringComparison.Ordinal) &&
                    !contentType.Any(char.IsWhiteSpace)))
            {
                return values;
            }

            errors.Add(ConfigurationMessages.UploadContentTypesInvalid);

            return [];
        }

        public Uri? OptionalAbsoluteUri(string key)
        {
            var value = OptionalTrimmed(key);
            if (value is null)
            {
                return null;
            }

            if (Uri.TryCreate(value.TrimEnd('/') + "/", UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https")
            {
                return uri;
            }

            errors.Add(ConfigurationMessages.AbsoluteUri(key));

            return null;
        }

        /// <summary>
        /// Heimdall's base address: HTTPS, or plain HTTP to a private network. A host name is accepted here
        /// and judged by the addresses it resolves to each time a connection is opened
        /// (<see cref="PrivateNetworkConnector" />); an IP address is judged now, so a public one stops
        /// startup. A user name or password in the URL stops startup too: the address is logged at startup.
        /// The scheme and address are judged first, so a URL wrong on both counts gets only that message.
        /// </summary>
        public Uri RequiredHeimdallBaseUri(string key)
        {
            var fallback = new Uri("https://unconfigured.invalid/");
            if (OptionalTrimmed(key) is null)
            {
                errors.Add(ConfigurationMessages.Required(key));

                return fallback;
            }

            var uri = OptionalAbsoluteUri(key);
            if (uri is null)
            {
                return fallback;
            }

            var acceptable = uri.Scheme == Uri.UriSchemeHttps ||
                (uri.Scheme == Uri.UriSchemeHttp &&
                 (uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
                  (IPAddress.TryParse(uri.DnsSafeHost, out var address) &&
                   PrivateNetworkConnector.IsPrivate(address))));
            if (!acceptable)
            {
                errors.Add(ConfigurationMessages.HeimdallBaseUri(key));

                return fallback;
            }

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                errors.Add(ConfigurationMessages.HeimdallBaseUriUserInfo(key));

                return fallback;
            }

            return uri;
        }

        /// <summary>
        /// An absolute HTTP or HTTPS URL taken as written. Unlike <see cref="OptionalAbsoluteUri" />, which
        /// adds the trailing slash a base address needs, this names a document, so nothing is appended; and
        /// unlike <see cref="RequiredHeimdallBaseUri" />, plain HTTP is accepted to any host: the document is
        /// public.
        /// </summary>
        public Uri RequiredHttpUri(string key)
        {
            var fallback = new Uri("http://unconfigured.invalid/");
            var value = OptionalTrimmed(key);
            if (value is null)
            {
                errors.Add(ConfigurationMessages.Required(key));

                return fallback;
            }

            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                return uri;
            }

            errors.Add(ConfigurationMessages.AbsoluteUri(key));

            return fallback;
        }

        public Guid RequiredGuid(string key)
        {
            if (Guid.TryParse(read(key), out var parsed) && parsed != Guid.Empty)
            {
                return parsed;
            }

            errors.Add(ConfigurationMessages.NonEmptyGuid(key));

            return Guid.Empty;
        }

        public string SpecificLocale(string key)
        {
            var value = OptionalTrimmed(key);
            if (value is null)
            {
                errors.Add(ConfigurationMessages.Required(key));

                return string.Empty;
            }

            if (TryGetSpecificCulture(value, out var name))
            {
                return name;
            }

            errors.Add(ConfigurationMessages.SpecificLocale(key));

            return string.Empty;
        }

        public IReadOnlyCollection<IPNetwork> Networks(string key)
        {
            var parts = List(key);
            var networks = new List<IPNetwork>(parts.Length);
            foreach (var part in parts)
            {
                if (!IPNetwork.TryParse(part, out var network))
                {
                    errors.Add(ConfigurationMessages.NetworksInvalid(key));

                    return [];
                }

                networks.Add(network);
            }

            return networks;
        }

        public IReadOnlyCollection<IPAddress> Addresses(string key)
        {
            var parts = List(key);
            var addresses = new List<IPAddress>(parts.Length);
            foreach (var part in parts)
            {
                if (!IPAddress.TryParse(part, out var address))
                {
                    errors.Add(ConfigurationMessages.AddressesInvalid(key));

                    return [];
                }

                addresses.Add(address);
            }

            return addresses;
        }

        /// <summary>
        /// Reads Kestrel's own port lists leniently: they are validated by Kestrel, and are read
        /// here only to detect a collision with the metrics port.
        /// </summary>
        public IReadOnlyCollection<int> PortList(params string[] keys) => keys
            .SelectMany(List)
            .Select(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                ? port
                : -1)
            .Where(port => port > 0)
            .Distinct()
            .ToArray();

        private string[] List(string key) =>
            (OptionalTrimmed(key) ?? string.Empty).Split(
                [',', ';'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private T Convert<T>(string key, T fallback, Func<string, T?> parse, string error)
            where T : struct
        {
            var value = OptionalTrimmed(key);
            if (value is null)
            {
                return fallback;
            }

            var parsed = parse(value);
            if (parsed.HasValue)
            {
                return parsed.Value;
            }

            errors.Add(error);

            return fallback;
        }

        private static bool IsCurrencyCode(string code) => code.Length == 3 && code.All(char.IsAsciiLetter);

        private static bool TryGetSpecificCulture(string value, out string name)
        {
            name = string.Empty;
            try
            {
                var culture = CultureInfo.GetCultureInfo(value, predefinedOnly: true);
                if (culture.IsNeutralCulture || culture.Name.Length == 0)
                {
                    return false;
                }

                _ = new RegionInfo(culture.Name);
                name = culture.Name;

                return true;
            }
            catch (ArgumentException)
            {
                // CultureInfo reports an unknown name only by throwing; it is translated into a
                // configuration error here and never escapes.
                return false;
            }
        }
    }
}

public sealed record FortunaOptionsParseResult(FortunaOptions Options, IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>Thrown once at startup, listing every configuration problem found.</summary>
public sealed class FortunaConfigurationException(IReadOnlyList<string> errors)
    : InvalidOperationException(
        $"{ConfigurationMessages.Invalid}{Environment.NewLine}{string.Join(Environment.NewLine, errors.Select(error => $" - {error}"))}")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}
