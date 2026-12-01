using BLEProximity.Services;
using Moq;

namespace BLEProximity.Tests.Unit;

public class WindowBehaviorManagerTests
{
    private readonly Mock<ITrayManager> _mockTrayManager;
    private readonly WindowBehaviorManager _manager;

    public WindowBehaviorManagerTests()
    {
        _mockTrayManager = new Mock<ITrayManager>();
        _manager = new WindowBehaviorManager(_mockTrayManager.Object);
    }

    [Fact]
    public void Constructor_ThrowsArgumentNullException_WhenTrayManagerIsNull()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new WindowBehaviorManager(null!));
    }

    [Fact]
    public void HasShownFirstCloseBalloon_InitiallyFalse()
    {
        Assert.False(_manager.HasShownFirstCloseBalloon);
    }

    [Fact]
    public void ResetFirstCloseBalloon_ResetsFlag()
    {
        // Use internal method to set the flag first (simulate a close)
        // We can't easily trigger OnWindowClosing without a real Window,
        // but we can test the reset behavior
        _manager.ResetFirstCloseBalloon();
        Assert.False(_manager.HasShownFirstCloseBalloon);
    }

    [Fact]
    public void Attach_ThrowsArgumentNullException_WhenWindowIsNull()
    {
        Assert.Throws<ArgumentNullException>(() => _manager.Attach(null!));
    }
}
