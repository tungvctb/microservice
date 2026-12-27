using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure.Kafka;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Order.Application.Orders.Commands;
using Order.Infrastructure.Persistence;

namespace Order.Tests;

/// <summary>
/// Outbox của Order: ghi cùng giao dịch với đơn, OutboxProcessor thật gửi đi rồi đánh dấu, gửi hỏng thì thử lại.
/// Mỗi test một database riêng vì OutboxProcessor quét cả bảng.
/// </summary>
public sealed class OrderOutboxTests
{
    private static async Task<object?> ScalarAsync(ServiceTestHost<OrderDbContext> host, string sql)
    {
        await using var connection = new NpgsqlConnection(host.Database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    [Fact]
    public async Task Don_va_dong_outbox_duoc_ghi_boi_cung_mot_giao_dich()
    {
        await using var host = await OrderTestHost.StartAsync();
        var order = await host.PlaceOrderAsync();
        Assert.Single(await host.OutboxForAsync(order.Id));

        // xmin là mã giao dịch đã ghi dòng: bằng nhau nghĩa là cùng một lần commit
        var sameTransaction = await ScalarAsync(host,
            $"SELECT (SELECT xmin::text FROM ordering.orders WHERE \"Id\" = '{order.Id}') = " +
            $"(SELECT xmin::text FROM ordering.outbox_messages WHERE \"AggregateId\" = '{order.Id}')");

        Assert.Equal(true, sameTransaction);
    }

    [Fact]
    public async Task Khong_ghi_duoc_outbox_thi_don_cung_khong_duoc_luu()
    {
        await using var host = await OrderTestHost.StartAsync();
        await ScalarAsync(host, """
            CREATE FUNCTION ordering.tu_choi() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'outbox đang hỏng'; END $$;
            CREATE TRIGGER tu_choi BEFORE INSERT ON ordering.outbox_messages
            FOR EACH ROW EXECUTE FUNCTION ordering.tu_choi();
            """);

        await Assert.ThrowsAsync<DbUpdateException>(() => host.PlaceOrderAsync());

        Assert.Equal(0, await host.WithDbAsync(db => db.Orders.CountAsync()));
        Assert.Equal(0, await host.WithDbAsync(db => db.OutboxMessages.CountAsync()));
    }

    [Fact]
    public async Task OutboxProcessor_gui_dung_noi_dung_roi_danh_dau_va_khong_gui_lai()
    {
        await using var host = await OrderTestHost.StartAsync();
        host.CurrentUser.CorrelationId = "req-123";
        var order = await host.PlaceOrderAsync();
        var row = Assert.Single(await host.OutboxForAsync(order.Id));
        Assert.Null(row.ProcessedOnUtc);
        Assert.Empty(host.Bus.Messages);   // chưa chạy processor thì chưa có gì ra bus

        await host.RunOutboxProcessorAsync();

        var message = Assert.Single(host.Bus.Messages);
        Assert.Equal((KafkaTopics.OrderEvents, order.Id.ToString(), row.Payload),
            (message.Topic, message.Key, message.Payload));
        Assert.Equal(("order.placed", "req-123"), (message.EventType, message.CorrelationId));

        var sent = Assert.Single(await host.OutboxForAsync(order.Id));
        Assert.NotNull(sent.ProcessedOnUtc);
        Assert.Equal((0, null), (sent.RetryCount, sent.Error));

        // Chạy lại processor (như khi service khởi động lại): dòng đã gửi không được gửi lần nữa
        var next = await host.PlaceOrderAsync();
        await host.RunOutboxProcessorAsync();
        Assert.Single(host.Bus.MessagesFor(order.Id.ToString()));
        Assert.Single(host.Bus.MessagesFor(next.Id.ToString()));
    }

    [Fact]
    public async Task Cac_event_cua_mot_don_cho_gui_cung_luc_thi_ra_dung_thu_tu_phat_sinh()
    {
        await using var host = await OrderTestHost.StartAsync();
        var order = await host.PlaceOrderAsync();
        await host.DeliverAsync(new PaymentSucceededIntegrationEvent
        {
            PaymentId = Guid.NewGuid(), OrderId = order.Id, CustomerId = order.CustomerId, Amount = 300_000m, TransactionRef = "TX-1"
        });
        DomainAssert.Succeeded(await host.SendAsync(new CompleteOrderCommand(order.Id)));
        Assert.Equal(3, await host.WithDbAsync(db => db.OutboxMessages.CountAsync(m => m.ProcessedOnUtc == null)));

        await host.RunOutboxProcessorAsync();

        // Service nhận mà thấy order.completed trước order.placed là xử lý sai
        Assert.Equal(new[] { "order.placed", "order.confirmed", "order.completed" },
            host.Bus.MessagesFor(order.Id.ToString()).Select(m => m.EventType));
    }

    [Fact]
    public async Task Gui_hong_thi_ghi_loi_va_thu_lai_o_vong_sau()
    {
        await using var host = await OrderTestHost.StartAsync();
        var order = await host.PlaceOrderAsync();
        host.Bus.FailNext(1, "Broker không trả lời");

        await host.RunOutboxProcessorAsync();

        Assert.Single(host.Bus.Messages);
        var row = Assert.Single(await host.OutboxForAsync(order.Id));
        Assert.NotNull(row.ProcessedOnUtc);
        Assert.Equal((1, null), (row.RetryCount, row.Error));   // gửi được thì xóa lỗi cũ, giữ số lần thử
    }

    [Fact]
    public async Task Gui_hong_du_so_lan_thi_dung_lai_va_giu_dong_outbox_kem_loi()
    {
        await using var host = await OrderTestHost.StartAsync(o => o.Settings["Outbox:MaxRetryCount"] = "2");
        var order = await host.PlaceOrderAsync();
        host.Bus.FailNext(int.MaxValue, "Broker không trả lời");

        await host.RunOutboxProcessorAsync();
        host.Bus.StopFailing();
        var next = await host.PlaceOrderAsync();
        await host.RunOutboxProcessorAsync();

        // Dòng hết lượt không tự gửi nữa, chờ người xử lý; dòng mới vẫn đi bình thường
        var stuck = Assert.Single(await host.OutboxForAsync(order.Id));
        Assert.Null(stuck.ProcessedOnUtc);
        Assert.Equal((2, "Broker không trả lời"), (stuck.RetryCount, stuck.Error));
        Assert.Empty(host.Bus.MessagesFor(order.Id.ToString()));
        Assert.Equal("order.placed", Assert.Single(host.Bus.MessagesFor(next.Id.ToString())).Headers[KafkaProducer.EventTypeHeader]);
    }
}
