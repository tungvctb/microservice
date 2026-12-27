using System.Text;
using System.Text.Json;
using BuildingBlocks.Application.Caching;
using BuildingBlocks.Application.Cqrs;
using BuildingBlocks.Application.Security;
using BuildingBlocks.Contracts.IntegrationEvents;
using BuildingBlocks.Core.Abstractions;
using BuildingBlocks.Core.Results;
using BuildingBlocks.Infrastructure.Idempotency;
using BuildingBlocks.Infrastructure.Kafka;
using BuildingBlocks.Infrastructure.Outbox;
using Confluent.Kafka;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BuildingBlocks.Testing;

public sealed class ServiceTestHostOptions
{
    /// <summary>Bootstrap servers của Kafka thật. Để null thì dùng bus giả (InMemoryEventBus).</summary>
    public string? KafkaBootstrapServers { get; init; }

    /// <summary>Cấu hình thêm hoặc ghi đè, khóa theo kiểu "Outbox:MaxRetryCount".</summary>
    public Dictionary<string, string?> Settings { get; } = new();

    /// <summary>Đăng ký chạy sau cùng: nơi thay cổng gRPC bằng bản giả, thêm handler ghi nhận.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }
}

/// <summary>
/// Dựng DI của một service như Program.cs của nó, trên một database tạm, không mở cổng nào.
/// Hạ tầng trong tiến trình là code thật (interceptor outbox, OutboxProcessor, KafkaConsumerService,
/// EfInboxStore, dispatcher). Chỉ thứ ở ngoài tiến trình bị thay: Redis luôn giả, Kafka giả khi không
/// có broker, gRPC do từng project test thay.
/// </summary>
public sealed class ServiceTestHost<TContext> : IAsyncDisposable
    where TContext : DbContext, IIntegrationDbContext
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WebApplication _app;
    private KafkaConsumerService? _consumer;

    private ServiceTestHost(WebApplication app, TestDatabase database, string consumerGroup, bool usesRealKafka)
    {
        _app = app;
        Database = database;
        ConsumerGroup = consumerGroup;
        UsesRealKafka = usesRealKafka;
    }

    public TestDatabase Database { get; }
    public IServiceProvider Services => _app.Services;

    /// <summary>Tên consumer group, cũng là tên consumer ghi trong bảng inbox.</summary>
    public string ConsumerGroup { get; }
    public bool UsesRealKafka { get; }

    public TestCurrentUser CurrentUser => Services.GetRequiredService<TestCurrentUser>();
    public InMemoryEventBus Bus => Services.GetRequiredService<InMemoryEventBus>();
    public InMemoryDistributedLock Locks => Services.GetRequiredService<InMemoryDistributedLock>();
    public InMemoryCacheService Cache => Services.GetRequiredService<InMemoryCacheService>();
    public InboxLog Inbox => Services.GetRequiredService<InboxLog>();
    public HandledEvents Handled => Services.GetRequiredService<HandledEvents>();
    public CapturedLogs Logs => Services.GetRequiredService<CapturedLogs>();

    /// <param name="label">Tên ngắn của service, dùng đặt tên database và consumer group.</param>
    /// <param name="compose">
    /// Phần đăng ký riêng của service, giữ khớp với Program.cs của nó (AddKafkaMessaging với consumer group
    /// được truyền vào, Add...Infrastructure, AddOutboxProcessing, Add...Application).
    /// </param>
    public static async Task<ServiceTestHost<TContext>> StartAsync(string label,
        Action<WebApplicationBuilder, string> compose, ServiceTestHostOptions? options = null)
    {
        options ??= new ServiceTestHostOptions();

        // Cổng 9 không ai nghe: lỡ có code nào dùng Kafka thật khi đang ở chế độ bus giả thì lỗi ngay
        const string kafkaKey = "Kafka:BootstrapServers";
        var kafka = options.Settings.GetValueOrDefault(kafkaKey) ?? options.KafkaBootstrapServers ?? "127.0.0.1:9";
        TestKafka.EnsureNotRealBroker(kafka, $"{kafkaKey} của host test");

        var database = await TestDatabase.CreateAsync(label);

        try
        {
            var consumerGroup = $"{label}-test-{Guid.NewGuid():N}"[..(label.Length + 14)];
            var usesRealKafka = options.KafkaBootstrapServers is not null;

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();

            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = database.ConnectionString,
                ["Kafka:RetryDelayMs"] = "20",
                ["Outbox:PollingIntervalSeconds"] = "1"
            };
            foreach (var (key, value) in options.Settings) settings[key] = value;
            settings[kafkaKey] = kafka;
            builder.Configuration.AddInMemoryCollection(settings);

            // Những gì AddServiceDefaults đăng ký mà tầng Application cần
            builder.Services.AddSingleton<TestCurrentUser>();
            builder.Services.AddSingleton<ICurrentUser>(sp => sp.GetRequiredService<TestCurrentUser>());
            builder.Services.AddSingleton<IDateTimeProvider, SystemDateTimeProvider>();

            compose(builder, consumerGroup);

            // Redis: luôn giả
            builder.Services.AddSingleton<InMemoryCacheService>();
            builder.Services.AddSingleton<ICacheService>(sp => sp.GetRequiredService<InMemoryCacheService>());
            builder.Services.AddSingleton<InMemoryDistributedLock>();
            builder.Services.AddSingleton<IDistributedLock>(sp => sp.GetRequiredService<InMemoryDistributedLock>());

            // Kafka: giả khi không có broker
            builder.Services.AddSingleton<InMemoryEventBus>();
            if (!usesRealKafka)
                builder.Services.AddSingleton<IEventBus>(sp => sp.GetRequiredService<InMemoryEventBus>());

            // Inbox vẫn là EfInboxStore, chỉ bọc thêm lớp ghi nhận
            builder.Services.AddSingleton<InboxLog>();
            builder.Services.AddScoped<IInboxStore>(sp => new RecordingInboxStore(
                ActivatorUtilities.CreateInstance<EfInboxStore<TContext>>(sp), sp.GetRequiredService<InboxLog>()));

            builder.Services.AddSingleton<HandledEvents>();
            builder.Services.AddSingleton<CapturedLogs>();
            builder.Services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<CapturedLogs>());

            options.ConfigureServices?.Invoke(builder.Services);

            var app = builder.Build();
            var host = new ServiceTestHost<TContext>(app, database, consumerGroup, usesRealKafka);

            await host.WithDbAsync(async db =>
            {
                // Lớp chặn thứ hai: DbContext của service phải đang trỏ đúng database tạm vừa tạo
                var target = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
                TestPostgres.EnsureNotRealDatabase(target, $"DbContext {typeof(TContext).Name}");
                if (target.Database != database.Name)
                    throw new InvalidOperationException(
                        $"{typeof(TContext).Name} trỏ vào database '{target.Database}', không phải database tạm '{database.Name}'.");

                await db.Database.MigrateAsync();
            });

            return host;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    // ---------- Database ----------

    public async Task<T> WithDbAsync<T>(Func<TContext, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TContext>());
    }

    public async Task WithDbAsync(Func<TContext, Task> work)
    {
        await using var scope = Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<TContext>());
    }

    /// <summary>Các dòng outbox của một aggregate, theo thứ tự phát sinh.</summary>
    public Task<List<OutboxMessage>> OutboxForAsync(Guid aggregateId) => OutboxForAsync(aggregateId.ToString());

    public Task<List<OutboxMessage>> OutboxForAsync(string aggregateId) =>
        WithDbAsync(db => db.OutboxMessages.AsNoTracking()
            .Where(m => m.AggregateId == aggregateId)
            .OrderBy(m => m.OccurredOnUtc)
            .ToListAsync());

    public Task<List<InboxMessage>> InboxForAsync(Guid eventId) =>
        WithDbAsync(db => db.InboxMessages.AsNoTracking().Where(m => m.EventId == eventId).ToListAsync());

    // ---------- Tầng ứng dụng ----------

    /// <summary>Gửi command qua dispatcher thật, mỗi lần một scope như một request.</summary>
    public async Task<Result<TResponse>> SendAsync<TResponse>(ICommand<TResponse> command)
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().Send(command);
    }

    public async Task<Result<TResponse>> AskAsync<TResponse>(IQuery<TResponse> query)
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDispatcher>().Ask(query);
    }

    // ---------- Việc chạy nền ----------

    /// <summary>Kiểu của các IHostedService đã đăng ký, là những gì host thật tự chạy. Ở đây không chạy chúng.</summary>
    public IReadOnlyList<Type> HostedServiceTypes =>
        Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();

    /// <summary>Chạy một BackgroundService thật của service (job, processor). Dispose để dừng.</summary>
    public async Task<IAsyncDisposable> StartBackgroundAsync<TService>() where TService : BackgroundService
    {
        var service = ActivatorUtilities.CreateInstance<TService>(Services);
        await service.StartAsync(CancellationToken.None);
        return new Running(service);
    }

    /// <summary>
    /// Chạy OutboxProcessor thật tới khi điều kiện đúng rồi dừng. Mặc định chờ tới khi không còn dòng nào
    /// đang đợi gửi.
    /// </summary>
    public async Task RunOutboxProcessorAsync(Func<TContext, Task<bool>>? until = null, TimeSpan? timeout = null)
    {
        var maxRetry = Services.GetRequiredService<IOptions<OutboxOptions>>().Value.MaxRetryCount;
        until ??= async db => !await db.OutboxMessages.AnyAsync(m => m.ProcessedOnUtc == null && m.RetryCount < maxRetry);

        await using var processor = await StartBackgroundAsync<OutboxProcessor<TContext>>();
        await Eventually.TrueAsync(() => WithDbAsync(until), "OutboxProcessor xử lý xong outbox", timeout, Problems);
    }

    /// <summary>
    /// Đưa một message cho KafkaConsumerService xử lý như vừa nhận từ broker: tra inbox, gọi handler,
    /// thử lại, đẩy DLQ, ghi inbox. Không cần broker.
    /// </summary>
    public Task DeliverAsync(PublishedMessage message)
    {
        _consumer ??= ActivatorUtilities.CreateInstance<KafkaConsumerService>(Services);

        var headers = new Headers();
        foreach (var (name, value) in message.Headers) headers.Add(name, Encoding.UTF8.GetBytes(value));

        var result = new ConsumeResult<string, string>
        {
            Topic = message.Topic,
            Message = new Message<string, string> { Key = message.Key, Value = message.Payload, Headers = headers }
        };

        return _consumer.ProcessWithRetryAsync(result, CancellationToken.None);
    }

    /// <summary>Đưa một event cho consumer, đóng gói đúng như outbox và KafkaProducer làm.</summary>
    public Task DeliverAsync(IntegrationEvent @event) => DeliverAsync(ToMessage(@event));

    public static PublishedMessage ToMessage(IntegrationEvent @event)
    {
        var headers = new Dictionary<string, string> { [KafkaProducer.EventTypeHeader] = @event.EventType };
        if (@event.CorrelationId is not null) headers[KafkaProducer.CorrelationHeader] = @event.CorrelationId;

        return new PublishedMessage(TopicResolver.For(@event), @event.AggregateId,
            JsonSerializer.Serialize(@event, @event.GetType(), JsonOptions), headers);
    }

    /// <summary>
    /// Kafka thật: tạo topic bằng KafkaTopicProvisioner rồi chạy KafkaConsumerService. Dispose để dừng.
    /// </summary>
    public async Task<IAsyncDisposable> StartKafkaConsumerAsync()
    {
        if (!UsesRealKafka)
            throw new InvalidOperationException("Host này dùng bus giả. Truyền KafkaBootstrapServers để dùng Kafka thật.");

        var provisioner = ActivatorUtilities.CreateInstance<KafkaTopicProvisioner>(Services);
        await provisioner.StartAsync(CancellationToken.None);
        await provisioner.ExecuteTask!;   // topic phải có trước khi consumer subscribe

        return await StartBackgroundAsync<KafkaConsumerService>();
    }

    /// <summary>Cảnh báo và lỗi service đã ghi, kèm vào thông báo khi test hết giờ chờ.</summary>
    public string Problems()
    {
        var entries = Logs.Entries;
        return entries.Count == 0
            ? "Service không ghi cảnh báo hay lỗi nào."
            : "Cảnh báo và lỗi của service:" + Environment.NewLine + string.Join(Environment.NewLine, entries.TakeLast(15));
    }

    /// <summary>Đưa các bản giả về trạng thái mặc định, gọi ở đầu mỗi test dùng chung host.</summary>
    public void ResetDoubles()
    {
        CurrentUser.Reset();
        Locks.Behavior = LockBehavior.Exclusive;
        Bus.StopFailing();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await Database.DisposeAsync();
    }

    private sealed class Running(BackgroundService service) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await service.StopAsync(timeout.Token);
            service.Dispose();
        }
    }
}
