using System.Diagnostics;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Infrastructure.Kafka;
using BuildingBlocks.Infrastructure.Outbox;
using BuildingBlocks.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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

    /// <summary>Đơn đã thanh toán và hoàn tất: ba event cùng AggregateId đang chờ gửi.</summary>
    private static async Task<Guid> OrderWithThreeEventsAsync(ServiceTestHost<OrderDbContext> host)
    {
        var order = await host.PlaceOrderAsync();
        await host.DeliverAsync(new PaymentSucceededIntegrationEvent
        {
            PaymentId = Guid.NewGuid(), OrderId = order.Id, CustomerId = order.CustomerId, Amount = 300_000m, TransactionRef = "TX-1"
        });
        DomainAssert.Succeeded(await host.SendAsync(new CompleteOrderCommand(order.Id)));
        return order.Id;
    }

    private static Task UntilAsync(ServiceTestHost<OrderDbContext> host, Func<Task<bool>> condition, string because) =>
        Eventually.TrueAsync(condition, because, TimeSpan.FromSeconds(15), host.Problems);

    private static async Task<bool> AllSentAsync(ServiceTestHost<OrderDbContext> host, Guid orderId) =>
        (await host.OutboxForAsync(orderId)).All(m => m.ProcessedOnUtc is not null);

    private static IEnumerable<string?> SentTypes(ServiceTestHost<OrderDbContext> host, Guid orderId) =>
        host.Bus.MessagesFor(orderId.ToString()).Select(m => m.EventType);

    private static readonly string[] ThreeEvents = { "order.placed", "order.confirmed", "order.completed" };

    [Fact]
    public async Task Event_dau_gui_hong_thi_event_sau_cua_don_do_cho_con_don_khac_van_di()
    {
        await using var host = await OrderTestHost.StartAsync();
        var a = await OrderWithThreeEventsAsync(host);
        var b = (await host.PlaceOrderAsync()).Id;
        host.Bus.FailFor(a.ToString());

        await using var processor = await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>();
        await UntilAsync(host, async () => await AllSentAsync(host, b)
            && (await host.OutboxForAsync(a))[0].RetryCount >= 2, "đơn B đã gửi, đơn A đã được thử lại");

        Assert.Empty(SentTypes(host, a));
        Assert.All((await host.OutboxForAsync(a)).Skip(1), m => Assert.Equal((null, 0), (m.ProcessedOnUtc, m.RetryCount)));

        host.Bus.StopFailing();
        await UntilAsync(host, () => AllSentAsync(host, a), "đơn A gửi đủ sau khi hết lỗi");
        Assert.Equal(ThreeEvents, SentTypes(host, a));
    }

    [Fact]
    public async Task Gui_hong_mot_lan_thi_cac_event_cua_don_van_ra_dung_thu_tu()
    {
        await using var host = await OrderTestHost.StartAsync();
        var a = await OrderWithThreeEventsAsync(host);
        host.Bus.FailFor(a.ToString(), times: 1);

        await host.RunOutboxProcessorAsync();

        Assert.Equal(ThreeEvents, SentTypes(host, a));
    }

    [Fact]
    public async Task Gui_hong_qua_nguong_bao_dong_thi_giu_dong_ghi_log_Error_roi_tu_gui_khi_het_loi()
    {
        await using var host = await OrderTestHost.StartAsync(o =>
        {
            o.Settings["Outbox:MaxRetryCount"] = "2";
            o.Settings["Outbox:MaxRetryDelaySeconds"] = "1";
        });
        var a = await OrderWithThreeEventsAsync(host);
        host.Bus.FailFor(a.ToString(), message: "Broker không trả lời");

        await using var processor = await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>();
        await UntilAsync(host, async () => (await host.OutboxForAsync(a))[0].RetryCount >= 3, "thử quá ngưỡng báo động");

        var rows = await host.OutboxForAsync(a);
        Assert.Equal((null, "Broker không trả lời"), (rows[0].ProcessedOnUtc, rows[0].Error));
        Assert.All(rows.Skip(1), m => Assert.Equal((null, 0), (m.ProcessedOnUtc, m.RetryCount)));
        Assert.Empty(SentTypes(host, a));

        // Dưới ngưỡng chỉ cảnh báo, từ ngưỡng trở đi là Error kèm đủ thông tin để tìm dòng kẹt
        var logs = host.Logs.Entries.Where(l => l.Message.Contains(rows[0].EventId.ToString())).ToList();
        Assert.Equal(LogLevel.Warning, logs[0].Level);
        var error = logs[1];
        Assert.Equal(LogLevel.Error, error.Level);
        foreach (var part in new[] { "order.placed", a.ToString(), "lần 2", "Broker không trả lời" })
            Assert.Contains(part, error.Message);

        host.Bus.StopFailing();
        await UntilAsync(host, () => AllSentAsync(host, a), "tự gửi đủ sau khi hết lỗi");
        Assert.Equal(ThreeEvents, SentTypes(host, a));
    }

    [Fact]
    public async Task Nhieu_don_loi_hon_BatchSize_thi_don_khac_van_gui_duoc()
    {
        await using var host = await OrderTestHost.StartAsync(o =>
        {
            o.Settings["Outbox:BatchSize"] = "2";
            o.Settings["Outbox:MaxRetryCount"] = "1000";   // không trông vào việc dòng lỗi bị loại sau vài lần
        });
        for (var i = 0; i < 3; i++) host.Bus.FailFor((await host.PlaceOrderAsync()).Id.ToString());
        var good = (await host.PlaceOrderAsync()).Id;

        await using var processor = await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>();
        await UntilAsync(host, () => AllSentAsync(host, good), "đơn không lỗi vẫn được gửi");

        Assert.Equal("order.placed", Assert.Single(SentTypes(host, good)));
    }

    [Fact]
    public async Task Gui_bi_treo_thi_het_thoi_han_tinh_la_loi_va_don_khac_van_di()
    {
        await using var host = await OrderTestHost.StartAsync(o =>
        {
            o.Settings["Outbox:PublishTimeoutSeconds"] = "1";
            o.Settings["Outbox:MaxRetryDelaySeconds"] = "1";
        });
        var a = await OrderWithThreeEventsAsync(host);
        var b = (await host.PlaceOrderAsync()).Id;
        host.Bus.HangFor(a.ToString());

        await using var processor = await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>();
        await UntilAsync(host, async () => await AllSentAsync(host, b)
            && (await host.OutboxForAsync(a))[0].RetryCount >= 1, "đơn B đã gửi, đơn A đã quá hạn");

        var rows = await host.OutboxForAsync(a);
        Assert.Equal((null, "quá 1 giây chưa gửi được"), (rows[0].ProcessedOnUtc, rows[0].Error));
        Assert.All(rows.Skip(1), m => Assert.Equal((null, 0), (m.ProcessedOnUtc, m.RetryCount)));
        Assert.Empty(SentTypes(host, a));

        host.Bus.StopFailing();
        await UntilAsync(host, () => AllSentAsync(host, a), "đơn A gửi đủ sau khi hết treo");
        Assert.Equal(ThreeEvents, SentTypes(host, a));
    }

    [Fact]
    public async Task Dung_service_luc_dang_gui_thi_khong_tinh_la_gui_loi()
    {
        await using var host = await OrderTestHost.StartAsync(o => o.Settings["Outbox:MaxRetryCount"] = "1");
        var a = (await host.PlaceOrderAsync()).Id;
        host.Bus.HangFor(a.ToString());

        await using (await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>())
            await UntilAsync(host, () => Task.FromResult(host.Bus.HungCalls(a.ToString()) > 0), "đang gửi thì treo");

        var row = Assert.Single(await host.OutboxForAsync(a));
        Assert.Equal((null, 0, null), (row.ProcessedOnUtc, row.RetryCount, row.Error));
        Assert.DoesNotContain(host.Logs.Entries, l => l.Category.Contains("OutboxProcessor"));
    }

    [Fact]
    public async Task Moi_lan_gui_hong_thi_cho_lau_gap_doi_roi_moi_thu_lai()
    {
        await using var host = await OrderTestHost.StartAsync();
        var a = (await host.PlaceOrderAsync()).Id;
        host.Bus.FailFor(a.ToString());

        var watch = Stopwatch.StartNew();
        await using var processor = await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>();
        await UntilAsync(host, async () => (await host.OutboxForAsync(a))[0].RetryCount >= 3, "thử ba lần");

        // Chu kỳ quét 1 giây: lần 2 sau ít nhất 1 giây, lần 3 sau thêm ít nhất 2 giây
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(2.9), $"Ba lần thử chỉ mất {watch.Elapsed}");
    }

    /// <summary>Giờ hệ thống chỉnh được, còn GetTimestamp() vẫn đếm theo đồng hồ chạy máy.</summary>
    private sealed class AdjustableClock : TimeProvider
    {
        private long _offsetTicks;

        public void Adjust(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

        public override DateTimeOffset GetUtcNow() =>
            base.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));
    }

    [Fact]
    public async Task Gio_he_thong_nhay_toi_giua_luc_cho_thi_van_cho_du_thoi_gian()
    {
        var clock = new AdjustableClock();
        await using var host = await OrderTestHost.StartAsync(clock: clock);
        var a = (await host.PlaceOrderAsync()).Id;
        host.Bus.FailFor(a.ToString());

        var watch = Stopwatch.StartNew();
        await using var processor = await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>();
        await UntilAsync(host, async () => (await host.OutboxForAsync(a))[0].RetryCount >= 2, "thử hai lần");
        clock.Adjust(TimeSpan.FromSeconds(2));
        await UntilAsync(host, async () => (await host.OutboxForAsync(a))[0].RetryCount >= 3, "thử ba lần");

        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(2.9), $"Ba lần thử chỉ mất {watch.Elapsed}");
    }

    [Fact]
    public async Task Gio_he_thong_lui_mot_gio_thi_lan_thu_ke_tiep_van_dung_han()
    {
        var clock = new AdjustableClock();
        await using var host = await OrderTestHost.StartAsync(clock: clock);
        var a = (await host.PlaceOrderAsync()).Id;
        host.Bus.FailFor(a.ToString());

        await using var processor = await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>();
        await UntilAsync(host, async () => (await host.OutboxForAsync(a))[0].RetryCount >= 1, "thử lần đầu");
        clock.Adjust(TimeSpan.FromHours(-1));

        await UntilAsync(host, async () => (await host.OutboxForAsync(a))[0].RetryCount >= 2, "thử lại dù giờ hệ thống lùi");
    }

    [Fact]
    public async Task So_lan_thu_rat_lon_khong_lam_tran_so_khi_tinh_thoi_gian_cho()
    {
        await using var host = await OrderTestHost.StartAsync(o => o.Settings["Outbox:MaxRetryDelaySeconds"] = "1");
        var a = (await host.PlaceOrderAsync()).Id;
        await ScalarAsync(host, "UPDATE ordering.outbox_messages SET \"RetryCount\" = 5000");
        host.Bus.FailFor(a.ToString());

        await using var processor = await host.StartBackgroundAsync<OutboxProcessor<OrderDbContext>>();
        await UntilAsync(host, async () => (await host.OutboxForAsync(a))[0].RetryCount >= 5002, "vẫn lưu được lần thử");

        host.Bus.StopFailing();
        await UntilAsync(host, () => AllSentAsync(host, a), "gửi được sau khi hết lỗi");
    }
}
