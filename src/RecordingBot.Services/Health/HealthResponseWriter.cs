using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace RecordingBot.Services.Health
{
    public static class HealthResponseWriter
    {
        private static readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

        /// <summary>
        /// Writes the report as JSON. Exceptions are left out on purpose, as the endpoint is public.
        /// </summary>
        public static Task WriteAsync(HttpContext context, HealthReport report)
        {
            var body = new
            {
                Status = report.Status.ToString(),
                Checks = report.Entries.ToDictionary(entry => entry.Key, entry => new
                {
                    Status = entry.Value.Status.ToString(),
                    // The framework uses the exception message as description when a check throws.
                    Description = entry.Value.Exception == null ? entry.Value.Description : "The check failed unexpectedly.",
                    Steps = entry.Value.Data,
                }),
            };

            return context.Response.WriteAsJsonAsync(body, _options, context.RequestAborted);
        }
    }
}
