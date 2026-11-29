using Microsoft.Extensions.DependencyInjection;
using Warden.Application.Monitoring;

namespace Warden.IntegrationTests;

public class MaintenanceTests
{
    // [R]IGHT: The file is expected next to the app and not in the current folder, which is C:\Windows\System32 for a Windows service.
    // Other tests have no pairs, so they are not affected by this file.
    [Fact]
    public async Task MaintenanceMode_UsesFileNextToTheApp()
    {
        // Arrange
        using var otherFolder = new OtherCurrentFolder();
        var path = Path.Combine(AppContext.BaseDirectory, "maintenance.txt");
        using var factory = new WardenApplicationFactory();
        var maintenanceMode = factory.Services.GetRequiredService<IMaintenanceMode>();

        try
        {
            await File.WriteAllTextAsync(path, "Shop");

            // Act
            var result = (await maintenanceMode.IsActiveAsync("Shop", CancellationToken.None),
                await maintenanceMode.IsActiveAsync("OrderService", CancellationToken.None));

            // Assert
            Assert.Equal((true, false), result);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
