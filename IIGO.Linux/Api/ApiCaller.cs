using IIGO.Api;
using IIGO.Services;

namespace IIGO.Linux.Api
{
    /// <summary>What the key behind an API request may do, beyond the area check RequireApiKey has already made</summary>
    internal static class ApiCaller
    {
        /// <summary>
        /// Whether the request's key has full access, which stands for the Administrator role in the API. Reads the
        /// key again, since RequireApiKey only passes on its name.
        /// </summary>
        public static async Task<bool> HasFullAccessAsync(HttpContext http)
        {
            var keys = http.RequestServices.GetRequiredService<ApiKeyService>();
            var key = await keys.ValidateAsync(http.Request.Headers[RequireApiKeyAttribute.HeaderName].FirstOrDefault());
            return key != null && ApiScopes.IsFullAccess(key.Scopes);
        }
    }
}
