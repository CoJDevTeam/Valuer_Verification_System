using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Data.SqlClient;

namespace Valuer_Verification_System.Services.Permissions
{
    /// <summary>Turns a login such as JOBURG\10112533 into the person's full name from UserManagement.</summary>
    public interface IUserDirectory
    {
        /// <summary>Full name of the login; the login itself when the person is not found. Empty in, empty out.</summary>
        string Name(string? login);
    }

    public sealed class UserDirectory : IUserDirectory
    {
        private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
        private readonly string? _cs;
        private readonly ILogger<UserDirectory> _log;
        private readonly object _gate = new();
        private Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _loadedAt = DateTime.MinValue;

        public UserDirectory(IConfiguration config, ILogger<UserDirectory> log)
        {
            _cs = config.GetConnectionString("UserManagement");
            _log = log;
        }

        public string Name(string? login)
        {
            if (string.IsNullOrWhiteSpace(login)) return "";
            var l = login.Trim();
            EnsureLoaded();
            return _map.TryGetValue(Key(l), out var n) ? n : l;
        }

        /// <summary>JOBURG\10112533 and 10112533 are the same person.</summary>
        private static string Key(string s)
        {
            s = s.Trim();
            var i = s.LastIndexOf('\\');
            return (i >= 0 ? s[(i + 1)..] : s).ToUpperInvariant();
        }

        private void EnsureLoaded()
        {
            if (DateTime.UtcNow - _loadedAt < Ttl) return;
            lock (_gate)
            {
                if (DateTime.UtcNow - _loadedAt < Ttl) return;
                _loadedAt = DateTime.UtcNow;            // do not retry on every call when the database is down
                if (string.IsNullOrWhiteSpace(_cs)) return;
                try
                {
                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    using var conn = new SqlConnection(_cs);
                    conn.Open();
                    using var cmd = new SqlCommand(@"
SELECT Username, UsernameOld, FirstName, SecondName, Surname
FROM [UserManagement].[dbo].[Users]
ORDER BY CASE WHEN ISNULL(Active, 1) = 1 THEN 0 ELSE 1 END", conn);
                    using var rd = cmd.ExecuteReader();
                    while (rd.Read())
                    {
                        string? S(int i) => rd.IsDBNull(i) ? null : rd.GetValue(i)?.ToString()?.Trim();
                        var name = string.Join(" ", new[] { S(2), S(3), S(4) }.Where(x => !string.IsNullOrWhiteSpace(x)));
                        if (name.Length == 0) continue;
                        foreach (var login in new[] { S(0), S(1) })
                            if (!string.IsNullOrWhiteSpace(login)) map.TryAdd(Key(login!), name);
                    }
                    _map = map;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Could not load the user names from UserManagement; logins are shown as they are.");
                }
            }
        }
    }

    /// <summary>Adds the signed-in person's full name to the claims (the login stays User.Identity.Name, the key rows are found by).</summary>
    public sealed class FullNameClaimsTransformation : IClaimsTransformation
    {
        public const string ClaimType = "vvs:fullname";
        private readonly IUserDirectory _dir;
        public FullNameClaimsTransformation(IUserDirectory dir) => _dir = dir;

        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            if (principal.Identity is not ClaimsIdentity id || !id.IsAuthenticated || principal.HasClaim(c => c.Type == ClaimType))
                return Task.FromResult(principal);

            var login = id.Name;
            if (string.IsNullOrWhiteSpace(login)) return Task.FromResult(principal);

            var clone = principal.Clone();
            ((ClaimsIdentity)clone.Identity!).AddClaim(new Claim(ClaimType, _dir.Name(login)));
            return Task.FromResult(clone);
        }
    }

    public static class UserNameExtensions
    {
        /// <summary>Full name for audit trails and screens (JABULANI SIBEKO). Use User.Identity.Name only as the key to find rows.</summary>
        public static string FullName(this ClaimsPrincipal? user)
            => user?.FindFirst(FullNameClaimsTransformation.ClaimType)?.Value
               ?? user?.Identity?.Name
               ?? "";
    }
}
