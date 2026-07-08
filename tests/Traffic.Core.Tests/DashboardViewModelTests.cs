using Traffic.Dashboard.Models;

namespace Traffic.Core.Tests;

public class DashboardViewModelTests
{
    [Fact]
    public void TotalDetections_ReflectsExpectedCount()
    {
        var vm = new DashboardViewModel { TotalDetections = 42 };
        Assert.Equal(42, vm.TotalDetections);
    }

    [Fact]
    public void TotalDetections_DefaultsToZero()
    {
        var vm = new DashboardViewModel();
        Assert.Equal(0, vm.TotalDetections);
    }
}
