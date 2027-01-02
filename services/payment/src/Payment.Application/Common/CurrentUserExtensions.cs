using BuildingBlocks.Application.Security;

namespace Payment.Application.Common;

internal static class CurrentUserExtensions
{
    /// <summary>Người của shop: xem được mọi giao dịch.</summary>
    public static bool IsStaff(this ICurrentUser user) => user.Roles.Any(r => r is "Admin" or "Manager");
}
