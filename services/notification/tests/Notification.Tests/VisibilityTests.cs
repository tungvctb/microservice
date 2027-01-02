using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Notification.Application.Notifications.Commands;
using Npgsql;

namespace Notification.Tests;

/// <summary>Ai thấy, ai đọc, ai xóa được một thông báo.</summary>
public sealed class VisibilityTests : NotificationTest
{
    [Theory]
    [InlineData("Manager", false, false, true, true)]
    [InlineData("Admin", false, true, false, true)]
    [InlineData("Customer", true, false, false, false)]
    [InlineData(null, true, true, true, true)]
    [InlineData("rieng-khach", true, false, false, false)]
    public async Task Chi_nguoi_dung_noi_nhan_thay_thong_bao(
        string? sendTo, bool customer, bool adminOnly, bool manager, bool both)
    {
        if (sendTo == "rieng-khach") await Host.NotifyAsync(recipientId: Customer.Id);
        else await Host.NotifyAsync(role: sendTo);

        foreach (var (account, sees) in new[]
                 { (Customer, customer), (AdminOnly, adminOnly), (Manager, manager), (Both, both) })
        {
            Assert.Equal(sees ? 1 : 0, (await Host.ListAsync(account)).Count);
            Assert.Equal(sees ? 1 : 0, await Host.UnreadAsync(account));
        }
    }

    [Fact]
    public async Task Thong_bao_co_ca_nguoi_nhan_lan_vai_tro_thi_chi_nguoi_nhan_thay()
    {
        await Host.NotifyAsync(recipientId: Customer.Id, role: "Manager");

        Assert.Single(await Host.ListAsync(Customer));
        Assert.Empty(await Host.ListAsync(Manager));
        Assert.Equal(0, await Host.UnreadAsync(Manager));
    }

    [Fact]
    public async Task Canh_bao_ton_kho_thap_chi_Manager_thay()
    {
        await Host.DeliverAsync(new LowStockDetectedIntegrationEvent
        {
            ProductId = Guid.NewGuid(), Sku = "AO-01", QuantityAvailable = 2, ReorderLevel = 5
        });

        Assert.Equal("Cảnh báo tồn kho thấp", Assert.Single(await Host.ListAsync(Manager)).Title);
        Assert.Empty(await Host.ListAsync(Customer));
        Assert.Empty(await Host.ListAsync(AdminOnly));
        Assert.Equal(0, await Host.UnreadAsync(Customer));
        Assert.Equal(0, await Host.UnreadAsync(AdminOnly));
    }

    [Fact]
    public async Task Mot_Manager_doc_thi_ca_vai_tro_la_da_doc()
    {
        var other = Account.New("Manager");
        var notification = await Host.NotifyAsync(role: "Manager");
        Assert.Equal(1, await Host.UnreadAsync(other));

        Host.SignInAs(Manager);
        DomainAssert.Succeeded(await Host.SendAsync(new MarkNotificationReadCommand(notification.Id)));

        Assert.True(Assert.Single(await Host.ListAsync(other)).IsRead);
        Assert.Equal(0, await Host.UnreadAsync(other));
    }

    [Fact]
    public async Task Doc_tat_ca_gom_thong_bao_rieng_va_cua_vai_tro_khong_dung_thong_bao_chung()
    {
        var other = Account.New("Manager");
        await Host.NotifyAsync(recipientId: Manager.Id, title: "rieng");
        await Host.NotifyAsync(role: "Manager", title: "vai-tro");
        await Host.NotifyAsync(title: "chung");
        await Host.NotifyAsync(recipientId: other.Id, title: "rieng-nguoi-khac");
        await Host.NotifyAsync(role: "Admin", title: "vai-khac");

        Host.SignInAs(Manager);
        var result = await Host.SendAsync(new MarkAllNotificationsReadCommand());

        Assert.Equal(2, result.Value);
        Assert.Equal((Manager.Id, 1), Host.Realtime().UnreadCounts[^1]);
        var mine = (await Host.ListAsync(Manager)).ToDictionary(n => n.Title, n => n.IsRead);
        Assert.True(mine["rieng"]);
        Assert.True(mine["vai-tro"]);
        Assert.False(mine["chung"]);
        Assert.Equal(1, await Host.UnreadAsync(Manager));

        var theirs = (await Host.ListAsync(other)).ToDictionary(n => n.Title, n => n.IsRead);
        Assert.True(theirs["vai-tro"]);
        Assert.False(theirs["rieng-nguoi-khac"]);
        Assert.False(Assert.Single(await Host.ListAsync(AdminOnly), n => n.Title == "vai-khac").IsRead);
    }

    [Fact]
    public async Task Khong_co_vai_tro_thi_khong_danh_dau_da_doc_duoc()
    {
        var notification = await Host.NotifyAsync(role: "Manager");

        foreach (var account in new[] { Customer, AdminOnly })
        {
            Host.SignInAs(account);
            DomainAssert.Failed(await Host.SendAsync(new MarkNotificationReadCommand(notification.Id)),
                "notification.forbidden", ErrorType.Forbidden);
        }

        Assert.False(Assert.Single(await Host.ListAsync(Manager)).IsRead);
    }

    [Fact]
    public async Task Khach_doc_tat_ca_thi_thong_bao_cua_vai_Manager_van_chua_doc()
    {
        await Host.NotifyAsync(role: "Manager");
        await Host.NotifyAsync(recipientId: Customer.Id);

        Host.SignInAs(Customer);
        Assert.Equal(1, (await Host.SendAsync(new MarkAllNotificationsReadCommand())).Value);

        Assert.False(Assert.Single(await Host.ListAsync(Manager)).IsRead);
        Assert.Equal(1, await Host.UnreadAsync(Manager));
    }

    [Fact]
    public async Task Thong_bao_co_ca_nguoi_nhan_lan_vai_tro_thi_chi_nguoi_nhan_danh_dau_doc_duoc()
    {
        var notification = await Host.NotifyAsync(recipientId: Customer.Id, role: "Manager");

        Host.SignInAs(Manager);
        DomainAssert.Failed(await Host.SendAsync(new MarkNotificationReadCommand(notification.Id)),
            "notification.forbidden", ErrorType.Forbidden);
        Assert.Equal(0, (await Host.SendAsync(new MarkAllNotificationsReadCommand())).Value);
        Assert.False(Assert.Single(await Host.ListAsync(Customer)).IsRead);

        Host.SignInAs(Customer);
        Assert.Equal(1, (await Host.SendAsync(new MarkAllNotificationsReadCommand())).Value);
        Assert.True(Assert.Single(await Host.ListAsync(Customer)).IsRead);
    }

    [Fact]
    public async Task Hai_Manager_cung_doc_mot_thong_bao_thi_cuoi_cung_la_da_doc()
    {
        var other = Account.New("Manager");
        var notification = await Host.NotifyAsync(role: "Manager");

        async Task ReadAsync(Account account)
        {
            Host.SignInAs(account);
            try
            {
                DomainAssert.Succeeded(await Host.SendAsync(new MarkNotificationReadCommand(notification.Id)));
            }
            catch (DbUpdateConcurrencyException)
            {
                // Người chậm nhận 409 của lỗi ghi trùng, không phải 500
            }
        }

        // Giữ khóa dòng để cả hai cùng đọc "chưa đọc" rồi mới ghi
        await using var holder = new NpgsqlConnection(Host.Database.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
                         "SELECT 1 FROM notification.notifications WHERE \"Id\" = @id FOR UPDATE", holder, transaction))
        {
            hold.Parameters.AddWithValue("id", notification.Id);
            await hold.ExecuteScalarAsync();
        }

        var first = Task.Run(() => ReadAsync(Manager));
        await Eventually.TrueAsync(async () => await Host.Database.WaitingOnLockAsync() == 1, "người đầu chờ ghi");
        var second = Task.Run(() => ReadAsync(other));
        await Eventually.TrueAsync(async () => await Host.Database.WaitingOnLockAsync() == 2, "cả hai chờ ghi");
        await transaction.CommitAsync();
        await Task.WhenAll(first, second);

        Assert.True(Assert.Single(await Host.ListAsync(Manager)).IsRead);
        Assert.Equal(0, await Host.UnreadAsync(other));
    }

    [Fact]
    public async Task Khong_dang_nhap_thi_khong_doc_duoc_gi()
    {
        var notification = await Host.NotifyAsync(role: "Manager");

        Host.CurrentUser.SignOut();

        DomainAssert.Failed(await Host.SendAsync(new MarkNotificationReadCommand(notification.Id)),
            "notification.unauthenticated", ErrorType.Unauthorized);
        DomainAssert.Failed(await Host.AskAsync(new Notification.Application.Notifications.Queries.GetMyNotificationsQuery()),
            "notification.unauthenticated", ErrorType.Unauthorized);
        Assert.False(Assert.Single(await Host.ListAsync(Manager)).IsRead);
    }

    [Fact]
    public async Task Doc_thong_bao_chung_thi_nguoi_khac_cung_thay_da_doc()
    {
        var notification = await Host.NotifyAsync();

        Host.SignInAs(Manager);
        DomainAssert.Succeeded(await Host.SendAsync(new MarkNotificationReadCommand(notification.Id)));

        Assert.True(Assert.Single(await Host.ListAsync(Both)).IsRead);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Manager")]
    public async Task Thong_bao_chung_va_cua_vai_tro_thi_khong_ai_xoa_duoc(string? role)
    {
        var notification = await Host.NotifyAsync(role: role);

        Host.SignInAs(Manager);
        DomainAssert.Failed(await Host.SendAsync(new DeleteNotificationCommand(notification.Id)),
            "notification.forbidden", ErrorType.Forbidden);

        Assert.Single(await Host.ListAsync(Manager));
        Assert.Single(await Host.ListAsync(Both));
    }

    [Fact]
    public async Task Thong_bao_rieng_thi_nguoi_nhan_xoa_duoc()
    {
        var notification = await Host.NotifyAsync(recipientId: Manager.Id);

        Host.SignInAs(Manager);
        DomainAssert.Succeeded(await Host.SendAsync(new DeleteNotificationCommand(notification.Id)));

        Assert.Empty(await Host.ListAsync(Manager));
    }
}
