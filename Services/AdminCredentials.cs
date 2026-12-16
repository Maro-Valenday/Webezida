using System.Security.Cryptography;

namespace Webezida.Services;

/// <summary>
/// The admin credential the login page actually compares against.
///
/// There is NO default. A historical plaintext credential was committed in appsettings.json and
/// duplicated as a literal fallback in the login page: a credential that is in the repository is a
/// credential that is public, so a deployment that forgot to override it shipped a known password
/// to the internet.
///
/// Behaviour:
/// <list type="bullet">
///   <item><b>Non-Development</b> and either value missing -> throw. The process does not start.
///         This is deliberate: a news admin panel reachable with a shipped password is worse than an
///         instance that refuses to boot until the operator supplies a secret.</item>
///   <item><b>Non-Development</b> and the password is the retired literal -> throw as well, so that
///         restoring the old appsettings.json cannot silently reintroduce the leak.</item>
///   <item><b>Development</b> and the password is missing -> generate a random one for this process
///         and log it. A developer must still be able to log in, but nothing is committed and every
///         restart produces a different password.</item>
/// </list>
///
/// Both values come from configuration, which means the environment variable names
/// <c>Admin__Login</c> and <c>Admin__Password</c> (the standard double-underscore mapping).
/// </summary>
public sealed class AdminCredentials
{
    // SHA-256 of the historical committed password. Keeping only this sentinel lets us reject an
    // old configuration without publishing the password itself. It is not used to authenticate users.
    private static readonly byte[] RetiredDefaultPasswordHash =
        Convert.FromHexString("04444a350b984a7e7ad3aac390317138bf77163ce88f4108461f881e4681e7f4");

    private const string DefaultDevelopmentLogin = "admin";

    private AdminCredentials(string login, string password, bool passwordGenerated)
    {
        Login = login;
        Password = password;
        PasswordGenerated = passwordGenerated;
    }

    public string Login { get; }

    public string Password { get; }

    /// <summary>True when no password was configured and this process generated an ephemeral one.</summary>
    public bool PasswordGenerated { get; }

    /// <summary>
    /// Constant-time credential check. Length is compared first, which is not secret: a wrong length
    /// cannot be narrowed down by timing beyond "the length differs".
    /// </summary>
    public bool Matches(string? login, string? password)
    {
        var givenLogin = System.Text.Encoding.UTF8.GetBytes(login ?? "");
        var wantLogin = System.Text.Encoding.UTF8.GetBytes(Login);
        var givenPass = System.Text.Encoding.UTF8.GetBytes(password ?? "");
        var wantPass = System.Text.Encoding.UTF8.GetBytes(Password);

        var loginOk = givenLogin.Length == wantLogin.Length &&
                      CryptographicOperations.FixedTimeEquals(givenLogin, wantLogin);
        var passOk = givenPass.Length == wantPass.Length &&
                     CryptographicOperations.FixedTimeEquals(givenPass, wantPass);

        return loginOk && passOk;
    }

    public static AdminCredentials FromConfiguration(
        IConfiguration cfg, IHostEnvironment env, ILogger log)
    {
        var login = (cfg["Admin:Login"] ?? "").Trim();
        var password = cfg["Admin:Password"] ?? "";

        if (!env.IsDevelopment())
        {
            var missing = new List<string>();
            if (login.Length == 0) missing.Add("Admin:Login         (environment variable Admin__Login)");
            if (string.IsNullOrWhiteSpace(password)) missing.Add("Admin:Password     (environment variable Admin__Password)");

            if (missing.Count > 0)
                throw new InvalidOperationException(MissingConfigurationBanner(env.EnvironmentName, missing));

            if (IsRetiredDefaultPassword(password))
                throw new InvalidOperationException(RetiredDefaultBanner(env.EnvironmentName));
        }

        if (login.Length == 0) login = DefaultDevelopmentLogin;

        if (string.IsNullOrWhiteSpace(password))
        {
            var generated = GeneratePassword();
            log.LogWarning(
                "Admin__Password is NOT SET. Generated a temporary Development-only password for this " +
                "process: {Login} / {Password}. It changes on every restart and is never written to disk. " +
                "Set Admin__Password to pin it.",
                login, generated);
            return new AdminCredentials(login, generated, passwordGenerated: true);
        }

        if (IsRetiredDefaultPassword(password))
            log.LogWarning(
                "Admin__Password matches a retired committed default. It is only accepted because the " +
                "environment is {Env}; never run a reachable deployment with it.",
                env.EnvironmentName);

        return new AdminCredentials(login, password, passwordGenerated: false);
    }

    private static string GeneratePassword() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static bool IsRetiredDefaultPassword(string password)
    {
        var candidate = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(password));
        return CryptographicOperations.FixedTimeEquals(candidate, RetiredDefaultPasswordHash);
    }

    private static string MissingConfigurationBanner(string environmentName, List<string> missing)
    {
        var nl = Environment.NewLine;
        var sb = new System.Text.StringBuilder();
        sb.Append(nl);
        sb.Append("################################################################################").Append(nl);
        sb.Append("##                                                                            ##").Append(nl);
        sb.Append("##  FATAL: Webezida admin credentials are not configured.                    ##").Append(nl);
        sb.Append("##  The process refuses to start.                                            ##").Append(nl);
        sb.Append("##                                                                            ##").Append(nl);
        sb.Append("################################################################################").Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##  Environment : ").Append(environmentName).Append(" (not Development)").Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##  Missing     :").Append(nl);
        foreach (var item in missing)
            sb.Append("##      - ").Append(item).Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##  There is no default password. A credential that ships in a repository is a").Append(nl);
        sb.Append("##  credential that is already public, so none is provided.").Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##  Set them as environment variables, for example:").Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##      Admin__Login=your-admin").Append(nl);
        sb.Append("##      Admin__Password=<a long random secret>").Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##  With docker compose:").Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##      cp .env.example .env      # then edit it").Append(nl);
        sb.Append("##      docker compose --env-file .env up -d").Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##  With systemd:").Append(nl);
        sb.Append("##").Append(nl);
        sb.Append("##      Environment=Admin__Login=your-admin").Append(nl);
        sb.Append("##      Environment=Admin__Password=<a long random secret>").Append(nl);
        sb.Append("################################################################################").Append(nl);
        sb.Append(nl);
        return sb.ToString();
    }

    private static string RetiredDefaultBanner(string environmentName)
    {
        var nl = Environment.NewLine;
        var sb = new System.Text.StringBuilder();
        sb.Append(nl);
        sb.Append("################################################################################").Append(nl);
        sb.Append("##  FATAL: Admin__Password is the RETIRED COMMITTED DEFAULT.                  ##").Append(nl);
        sb.Append("##                                                                            ##").Append(nl);
        sb.Append("##  The historical value was committed in appsettings.json and is therefore public.      ##").Append(nl);
        sb.Append("##  It is rejected in environment '").Append(environmentName).Append("'.                                  ##").Append(nl);
        sb.Append("##                                                                            ##").Append(nl);
        sb.Append("##  Set a different value:                                                    ##").Append(nl);
        sb.Append("##      Admin__Password=<a long random secret>                                ##").Append(nl);
        sb.Append("################################################################################").Append(nl);
        sb.Append(nl);
        return sb.ToString();
    }
}
