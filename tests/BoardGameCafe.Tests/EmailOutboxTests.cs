using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Infrastructure.Email;
using BoardGameCafe.Web.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BoardGameCafe.Tests;

public class EmailOutboxTests
{
    private static readonly BrevoEmailMessage SampleMessage = new(
        "customer@example.test",
        "Customer",
        "Subject line",
        "<p>Hello</p>",
        "Hello");

    [Theory]
    [InlineData(200, BrevoDeliveryOutcome.Success)]
    [InlineData(201, BrevoDeliveryOutcome.Success)]
    [InlineData(400, BrevoDeliveryOutcome.PermanentFailure)]
    [InlineData(404, BrevoDeliveryOutcome.PermanentFailure)]
    [InlineData(422, BrevoDeliveryOutcome.PermanentFailure)]
    [InlineData(401, BrevoDeliveryOutcome.ConfigurationFailure)]
    [InlineData(403, BrevoDeliveryOutcome.ConfigurationFailure)]
    [InlineData(408, BrevoDeliveryOutcome.TransientFailure)]
    [InlineData(429, BrevoDeliveryOutcome.TransientFailure)]
    [InlineData(500, BrevoDeliveryOutcome.TransientFailure)]
    [InlineData(503, BrevoDeliveryOutcome.TransientFailure)]
    public void ClassifyStatus_MapsHttpStatusToDocumentedOutcome(int statusCode, BrevoDeliveryOutcome expected)
    {
        Assert.Equal(expected, EmailDeliveryPolicy.ClassifyStatus(statusCode));
    }

    [Fact]
    public void ComputeBackoff_UsesConfiguredStepsWithBoundedJitter()
    {
        var options = TestEmailOptions.Create().Outbox;

        Assert.InRange(EmailDeliveryPolicy.ComputeBackoff(1, options, 0).TotalSeconds, 53.9, 54.1);
        Assert.InRange(EmailDeliveryPolicy.ComputeBackoff(1, options, 0.5).TotalSeconds, 59.9, 60.1);
        Assert.InRange(EmailDeliveryPolicy.ComputeBackoff(1, options, 1).TotalSeconds, 65.9, 66.1);
        Assert.InRange(EmailDeliveryPolicy.ComputeBackoff(2, options, 0.5).TotalSeconds, 299.9, 300.1);
        Assert.InRange(EmailDeliveryPolicy.ComputeBackoff(3, options, 0.5).TotalSeconds, 899.9, 900.1);
        Assert.InRange(EmailDeliveryPolicy.ComputeBackoff(4, options, 0.5).TotalSeconds, 3599.9, 3600.1);
        Assert.InRange(EmailDeliveryPolicy.ComputeBackoff(2, options, 0).TotalSeconds, 269.9, 270.1);
        Assert.InRange(EmailDeliveryPolicy.ComputeBackoff(2, options, 1).TotalSeconds, 329.9, 330.1);
    }

    [Fact]
    public void SanitizeMessage_RedactsSecretAndEmailAddressesAndLimitsLength()
    {
        var message = "Delivery to customer@example.test failed\nwith key "
                      + TestEmailOptions.ApiKey
                      + " and extra details "
                      + new string('x', 200);

        var sanitized = EmailDeliveryPolicy.SanitizeMessage(message, TestEmailOptions.ApiKey, maxLength: 60);

        Assert.NotNull(sanitized);
        Assert.DoesNotContain(TestEmailOptions.ApiKey, sanitized);
        Assert.DoesNotContain("customer@example.test", sanitized);
        Assert.DoesNotContain('\n', sanitized);
        Assert.Contains("[redacted-email]", sanitized);
        Assert.Contains("[redacted]", sanitized);
        Assert.True(sanitized.Length <= 60);
        Assert.EndsWith("...", sanitized);
    }

    [Fact]
    public void ValidateForSending_ValidOptions_ReturnsNoError()
    {
        Assert.Null(EmailOptionsValidator.ValidateForSending(TestEmailOptions.Create()));
    }

    [Fact]
    public void ValidateForSending_InvalidConfigurations_ReturnErrorsWithoutSecretValues()
    {
        var cases = new (Action<EmailOptions> Configure, string ExpectedField)[]
        {
            (options => options.Brevo.ApiKey = "", "Email:Brevo:ApiKey"),
            (options => options.Brevo.SenderEmail = "not-an-email", "Email:Brevo:SenderEmail"),
            (options => options.Brevo.SenderName = " ", "Email:Brevo:SenderName"),
            (options => options.Brevo.ReplyToEmail = "bad-reply", "Email:Brevo:ReplyToEmail"),
            (options => options.Brevo.BaseUrl = "http://api.brevo.test/v3/", "Email:Brevo:BaseUrl"),
            (options => options.Outbox.LeaseSeconds = options.Outbox.HttpTimeoutSeconds, "Email:Outbox:LeaseSeconds"),
            (options => options.Outbox.MaxAttempts = 0, "Email:Outbox:MaxAttempts"),
            (options => options.Outbox.TimeZoneId = "Not/AZone", "Email:Outbox:TimeZoneId")
        };

        foreach (var (configure, expectedField) in cases)
        {
            var options = TestEmailOptions.Create(configure);
            var error = EmailOptionsValidator.ValidateForSending(options);
            Assert.NotNull(error);
            Assert.Contains(expectedField, error);
            Assert.DoesNotContain(TestEmailOptions.ApiKey, error);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("not-an-email", false)]
    [InlineData("missing-domain@", false)]
    [InlineData("customer@example.test", true)]
    [InlineData(" customer@example.test ", true)]
    public void IsValidEmail_HandlesMissingAndMalformedAddresses(string? email, bool expected)
    {
        Assert.Equal(expected, EmailOptionsValidator.IsValidEmail(email));
    }

    [Fact]
    public async Task BrevoClient_Success_PostsExpectedJsonToHttpsEndpointWithApiKeyHeader()
    {
        var (client, handler, _) = CreateBrevoClient(
            (_, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.Created,
                "{\"messageId\":\"<msg-123@test>\"}")));

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(BrevoDeliveryOutcome.Success, result.Outcome);
        Assert.Equal("<msg-123@test>", result.MessageId);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.brevo.test/v3/smtp/email", request.RequestUri!.AbsoluteUri);
        Assert.Equal(TestEmailOptions.ApiKey, request.ApiKey);
        Assert.Contains("application/json", request.Accept);
        Assert.Contains("application/json", request.ContentType);
        Assert.DoesNotContain(TestEmailOptions.ApiKey, request.Body);
        Assert.DoesNotContain(TestEmailOptions.ApiKey, request.RequestUri.ToString());

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        Assert.Equal("noreply@boardgamecafe.test", root.GetProperty("sender").GetProperty("email").GetString());
        Assert.Equal("BoardGame Café", root.GetProperty("sender").GetProperty("name").GetString());
        Assert.Equal("customer@example.test", root.GetProperty("to")[0].GetProperty("email").GetString());
        Assert.Equal("Customer", root.GetProperty("to")[0].GetProperty("name").GetString());
        Assert.Equal("Subject line", root.GetProperty("subject").GetString());
        Assert.Equal("<p>Hello</p>", root.GetProperty("htmlContent").GetString());
        Assert.Equal("Hello", root.GetProperty("textContent").GetString());
        Assert.False(root.TryGetProperty("replyTo", out _));
        Assert.False(root.TryGetProperty("headers", out _));
        Assert.False(root.TryGetProperty("attachment", out _));
        Assert.Equal(5, root.EnumerateObject().Count());
    }

    [Fact]
    public async Task BrevoClient_ConfiguredReplyTo_IsIncludedInPayload()
    {
        var (client, handler, _) = CreateBrevoClient(
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.Created, "{\"messageId\":\"msg-1\"}")),
            options => options.Brevo.ReplyToEmail = "reply@boardgamecafe.test");

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(BrevoDeliveryOutcome.Success, result.Outcome);
        using var document = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
        Assert.Equal(
            "reply@boardgamecafe.test",
            document.RootElement.GetProperty("replyTo").GetProperty("email").GetString());
    }

    [Theory]
    [InlineData(400, BrevoDeliveryOutcome.PermanentFailure)]
    [InlineData(422, BrevoDeliveryOutcome.PermanentFailure)]
    [InlineData(401, BrevoDeliveryOutcome.ConfigurationFailure)]
    [InlineData(403, BrevoDeliveryOutcome.ConfigurationFailure)]
    [InlineData(408, BrevoDeliveryOutcome.TransientFailure)]
    [InlineData(429, BrevoDeliveryOutcome.TransientFailure)]
    [InlineData(500, BrevoDeliveryOutcome.TransientFailure)]
    [InlineData(503, BrevoDeliveryOutcome.TransientFailure)]
    public async Task BrevoClient_NonSuccessStatus_IsClassified(int statusCode, BrevoDeliveryOutcome expected)
    {
        var (client, _, _) = CreateBrevoClient(
            (_, _) => Task.FromResult(JsonResponse((HttpStatusCode)statusCode, "{}")));

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal($"http-{statusCode}", result.ErrorCode);
        Assert.Equal($"Brevo responded with HTTP {statusCode}.", result.ErrorMessage);
    }

    [Fact]
    public async Task BrevoClient_BadRequest_ReadsBrevoErrorCodeAndMessage()
    {
        var (client, _, _) = CreateBrevoClient(
            (_, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.BadRequest,
                "{\"code\":\"invalid_parameter\",\"message\":\"The email address is invalid.\"}")));

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(BrevoDeliveryOutcome.PermanentFailure, result.Outcome);
        Assert.Equal("invalid_parameter", result.ErrorCode);
        Assert.Equal("The email address is invalid.", result.ErrorMessage);
        Assert.Null(result.RetryAfter);
    }

    [Fact]
    public async Task BrevoClient_TooManyRequests_ReadsRetryAfterHeader()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var response = JsonResponse(
                (HttpStatusCode)429,
                "{\"code\":\"too_many_requests\",\"message\":\"Slow down.\"}");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            return response;
        });
        var client = new BrevoEmailClient(
            new HttpClient(handler),
            Options.Create(TestEmailOptions.Create()),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero)),
            NullLogger<BrevoEmailClient>.Instance);

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(BrevoDeliveryOutcome.TransientFailure, result.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(90), result.RetryAfter);
    }

    [Fact]
    public async Task BrevoClient_ErrorBody_IsSanitizedBeforeItIsReturnedForStorage()
    {
        var body = JsonSerializer.Serialize(new
        {
            code = "internal_error",
            message = "Delivery to customer@example.test failed with key "
                      + TestEmailOptions.ApiKey
                      + " and further internal details that should be shortened "
                      + new string('x', 600)
        });
        var (client, _, _) = CreateBrevoClient(
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.InternalServerError, body)));

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(BrevoDeliveryOutcome.TransientFailure, result.Outcome);
        Assert.Equal("internal_error", result.ErrorCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.DoesNotContain(TestEmailOptions.ApiKey, result.ErrorMessage);
        Assert.DoesNotContain("customer@example.test", result.ErrorMessage);
        Assert.DoesNotContain('\n', result.ErrorMessage);
        Assert.True(result.ErrorMessage.Length <= 500);
    }

    [Fact]
    public async Task BrevoClient_NetworkError_IsTransient()
    {
        var (client, _, _) = CreateBrevoClient((_, _) => throw new HttpRequestException("network down"));

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(BrevoDeliveryOutcome.TransientFailure, result.Outcome);
        Assert.Equal(EmailOutboxErrorCodes.NetworkError, result.ErrorCode);
    }

    [Fact]
    public async Task BrevoClient_Timeout_IsTransient()
    {
        var (client, _, _) = CreateBrevoClient((_, _) => throw new TaskCanceledException("simulated timeout"));

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(BrevoDeliveryOutcome.TransientFailure, result.Outcome);
        Assert.Equal(EmailOutboxErrorCodes.Timeout, result.ErrorCode);
    }

    [Fact]
    public async Task BrevoClient_CallerCancellation_IsPropagated()
    {
        var (client, handler, _) = CreateBrevoClient(
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.Created, "{}")));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SendAsync(SampleMessage, cts.Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task BrevoClient_InvalidOrMissingConfiguration_DoesNotCallHttpHandler()
    {
        var configurations = new Action<EmailOptions>[]
        {
            options => options.Brevo.ApiKey = "",
            options => options.Brevo.SenderEmail = "not-an-email",
            options => options.Brevo.SenderName = " ",
            options => options.Brevo.BaseUrl = "http://api.brevo.test/v3/"
        };

        foreach (var configure in configurations)
        {
            var calls = 0;
            var (client, _, _) = CreateBrevoClient(
                (_, _) =>
                {
                    calls++;
                    return Task.FromResult(JsonResponse(HttpStatusCode.Created, "{}"));
                },
                configure);

            var result = await client.SendAsync(SampleMessage, CancellationToken.None);

            Assert.Equal(BrevoDeliveryOutcome.ConfigurationFailure, result.Outcome);
            Assert.Equal(EmailOutboxErrorCodes.ConfigurationInvalid, result.ErrorCode);
            Assert.Equal(0, calls);
        }
    }

    [Fact]
    public async Task BrevoClient_SuccessWithoutReadableBody_StillReturnsSuccess()
    {
        var (client, _, _) = CreateBrevoClient(
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.Created, "not-json")));

        var result = await client.SendAsync(SampleMessage, CancellationToken.None);

        Assert.Equal(BrevoDeliveryOutcome.Success, result.Outcome);
        Assert.Null(result.MessageId);
    }

    [Fact]
    public async Task Processor_WhenDisabled_DoesNotCreateScopeOrPoll()
    {
        var factory = new ThrowingScopeFactory();
        var options = TestEmailOptions.Create(configure => configure.Outbox.Enabled = false);
        var processor = new EmailOutboxProcessor(
            factory,
            Options.Create(options),
            TimeProvider.System,
            NullLogger<EmailOutboxProcessor>.Instance);

        await processor.StartAsync(CancellationToken.None);
        Assert.NotNull(processor.ExecuteTask);
        await processor.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        await processor.StopAsync(CancellationToken.None);

        Assert.False(factory.WasCalled);
    }

    [Fact]
    public async Task Processor_WhenEnabledWithoutApiKey_DoesNotCreateScopeOrPoll()
    {
        var factory = new ThrowingScopeFactory();
        var options = TestEmailOptions.Create(configure => configure.Brevo.ApiKey = "");
        var processor = new EmailOutboxProcessor(
            factory,
            Options.Create(options),
            TimeProvider.System,
            NullLogger<EmailOutboxProcessor>.Instance);

        await processor.StartAsync(CancellationToken.None);
        Assert.NotNull(processor.ExecuteTask);
        await processor.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        await processor.StopAsync(CancellationToken.None);

        Assert.False(factory.WasCalled);
    }

    [Fact]
    public async Task Dispatcher_PendingMessageOnInMemoryProvider_MarksSent()
    {
        var now = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        var options = TestEmailOptions.Create();
        await using var db = CreateInMemoryContext();
        var message = TestEmailData.CreatePending(now.UtcDateTime);
        db.EmailOutboxMessages.Add(message);
        await db.SaveChangesAsync();
        var client = new StubBrevoEmailClient
        {
            Handler = (_, _) => Task.FromResult(new BrevoEmailResult(BrevoDeliveryOutcome.Success, MessageId: "msg-1"))
        };
        var dispatcher = TestEmailData.CreateDispatcher(db, client, options, time);

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, result.Claimed);
        Assert.Equal(1, result.Sent);
        Assert.Equal(0, result.Failed);
        var sent = Assert.Single(client.Sent);
        Assert.Equal("recipient@example.test", sent.ToEmail);
        Assert.Contains("Test Customer", sent.TextBody);
        var stored = await db.EmailOutboxMessages.AsNoTracking().SingleAsync(item => item.Id == message.Id);
        Assert.Equal(EmailOutboxStatus.Sent, stored.Status);
        Assert.Equal("msg-1", stored.BrevoMessageId);
        Assert.NotNull(stored.SentAt);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Null(stored.ClaimToken);
        Assert.Null(stored.LockedUntil);
        Assert.Null(stored.LastErrorCode);
    }

    [Fact]
    public async Task Dispatcher_TransientFailureOnInMemoryProvider_SchedulesBackoffRetry()
    {
        var now = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        var options = TestEmailOptions.Create();
        await using var db = CreateInMemoryContext();
        var message = TestEmailData.CreatePending(now.UtcDateTime);
        db.EmailOutboxMessages.Add(message);
        await db.SaveChangesAsync();
        var client = new StubBrevoEmailClient
        {
            Handler = (_, _) => Task.FromResult(new BrevoEmailResult(
                BrevoDeliveryOutcome.TransientFailure,
                ErrorCode: "http-503",
                ErrorMessage: "Service unavailable."))
        };
        var dispatcher = TestEmailData.CreateDispatcher(db, client, options, time);

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, result.Claimed);
        Assert.Equal(1, result.Retried);
        var stored = await db.EmailOutboxMessages.AsNoTracking().SingleAsync(item => item.Id == message.Id);
        Assert.Equal(EmailOutboxStatus.Pending, stored.Status);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal("http-503", stored.LastErrorCode);
        Assert.InRange(
            (stored.NextAttemptAt - now.UtcDateTime).TotalSeconds,
            53.9,
            66.1);
        Assert.Null(stored.ClaimToken);
        Assert.Null(stored.LockedUntil);
    }

    private static AppDbContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"EmailOutboxUnit_{Guid.NewGuid():N}")
            .Options;
        return new AppDbContext(options);
    }

    private static (BrevoEmailClient Client, StubHttpMessageHandler Handler, FakeTimeProvider Time) CreateBrevoClient(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
        Action<EmailOptions>? configure = null,
        DateTimeOffset? now = null)
    {
        var handler = new StubHttpMessageHandler(responder);
        var httpClient = new HttpClient(handler);
        var options = TestEmailOptions.Create(configure);
        var timeProvider = new FakeTimeProvider(now ?? new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var client = new BrevoEmailClient(
            httpClient,
            Options.Create(options),
            timeProvider,
            NullLogger<BrevoEmailClient>.Instance);
        return (client, handler, timeProvider);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class ThrowingScopeFactory : IServiceScopeFactory
    {
        public bool WasCalled { get; private set; }

        public IServiceScope CreateScope()
        {
            WasCalled = true;
            throw new InvalidOperationException("The worker must not create a scope when it is disabled or misconfigured.");
        }
    }
}
