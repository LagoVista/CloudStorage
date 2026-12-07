using System;
using System.Security.Cryptography;
using System.Text;

namespace LagoVista.CloudStorage.Storage
{
    /// <summary>Deterministic, normalized ID for software-owned metric declarations.</summary>
    public static class MetricDefinitionIdentity
    {
        public static string ForKey(string key)
        {
            if (String.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes("metric-definition:" + key.Trim())), 0, 16)
                    .Replace("-", String.Empty);
        }
    }
}
