using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace IntelOrca.Biohazard.BioRand
{
    /// <summary>
    /// Explains why the server refused a request made with the client ID and secret of an app.
    /// </summary>
    internal static class HttpRefusal
    {
        internal const int MaxServerTextLength = 200;

        /// <summary>
        /// Gets a message for a 401 or 403 response, or <c>null</c> for any other status.
        /// </summary>
        public static async Task<string?> GetMessageAsync(HttpResponseMessage response)
        {
            var message = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "The client ID or secret was not accepted (401 Unauthorized).",
                HttpStatusCode.Forbidden => "The app has no generator permission for this game (403 Forbidden).",
                _ => null
            };
            if (message == null)
                return null;

            var serverText = await GetServerTextAsync(response);
            return serverText.Length == 0 ? message : $"{message} Server response: {serverText}";
        }

        private static async Task<string> GetServerTextAsync(HttpResponseMessage response)
        {
            // Anything but plain text (e.g. the HTML error page of a proxy) is not worth logging
            var mediaType = response.Content?.Headers.ContentType?.MediaType;
            if (mediaType != "text/plain")
                return "";

            string text;
            try
            {
                text = await response.Content!.ReadAsStringAsync();
            }
            catch
            {
                // The status alone is still worth reporting
                return "";
            }

            // Keep it to one line, and keep control characters away from the console
            text = Regex.Replace(text, @"[\s\p{C}]+", " ").Trim();
            return text.Length <= MaxServerTextLength
                ? text
                : text.Substring(0, MaxServerTextLength) + "...";
        }
    }
}
