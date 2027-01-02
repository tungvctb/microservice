using BuildingBlocks.Core.Abstractions;

namespace Payment.Tests;

/// <summary>Đồng hồ chỉnh được. Mặc định đứng yên ở một giây tròn để so mốc 5 phút cho chính xác.</summary>
public sealed class TestClock : IDateTimeProvider
{
    private static readonly DateTime Start = new(2027, 1, 2, 8, 0, 0, DateTimeKind.Utc);

    public DateTime UtcNow { get; private set; } = Start;

    public void Advance(TimeSpan by) => UtcNow += by;
    public void Reset() => UtcNow = Start;
}
