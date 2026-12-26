using Scalar.AspNetCore;

namespace Warden.Setup;

/// <summary>
/// Adds the API and its documentation.
/// </summary>
public static class ApiSetup
{
    public static void AddApi(this WebApplicationBuilder builder)
    {
        builder.Services.AddControllers();

        // Register OpenAPI – the native .NET solution for typed schema generation from controller attributes and DTOs.
        builder.Services.AddOpenApi("v1", options =>
        {
            options.AddDocumentTransformer((document, context, ct) =>
            {
                document.Info.Title = "Warden API";
                document.Info.Version = "v1";
                document.Info.Description = "Real-time health status of all monitored service pairs.";
                return Task.CompletedTask;
            });
        });
    }

    public static void MapApi(this WebApplication app)
    {
        // The documentation of the API is only needed for development. It should not be public.
        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
            app.MapScalarApiReference();
        }

        app.MapControllers();
    }
}
