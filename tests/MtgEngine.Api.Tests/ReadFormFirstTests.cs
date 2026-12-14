using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MtgEngine.Api.Errors;

namespace MtgEngine.Api.Tests;

/// <summary>
/// <see cref="ReadFormFirstAttribute"/> on a broken upload (#116 re-review). The body is a stream
/// that fails the way Kestrel's request body does, so each case is the same on every runner: a
/// socket test raced the server's own abort and was flaky on CI.
/// </summary>
public sealed class ReadFormFirstTests
{
    private const string Boundary = "b";
    private const string UploadPath = "/api/collections/1/import/preview";

    /// <summary>The services the filter builds its ProblemDetails from, as the app registers them.</summary>
    private static readonly IServiceProvider Services =
        new ServiceCollection().AddLogging().AddProblemDetails().AddMvcCore().Services.BuildServiceProvider();

    /// <summary>The RFC 9110 section MVC names for each status this filter answers with.</summary>
    private static readonly Dictionary<int, string> ExpectedType = new()
    {
        [StatusCodes.Status400BadRequest] = "https://tools.ietf.org/html/rfc9110#section-15.5.1",
        [StatusCodes.Status408RequestTimeout] = "https://tools.ietf.org/html/rfc9110#section-15.5.9",
    };

    /// <summary>A request body that hands out <paramref name="prefix"/> and then throws <paramref name="failure"/>.</summary>
    private sealed class FailingBody(byte[] prefix, Exception failure) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_at >= prefix.Length)
                throw failure;
            var n = Math.Min(count, prefix.Length - _at);
            Array.Copy(prefix, _at, buffer, offset, n);
            _at += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromResult(Read(buffer, offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var bytes = new byte[buffer.Length];
            var n = Read(bytes, 0, bytes.Length);
            bytes.AsSpan(0, n).CopyTo(buffer.Span);
            return ValueTask.FromResult(n);
        }
    }

    private static async Task<(IActionResult? Result, bool Ran)> RunAsync(Stream body)
    {
        var http = new DefaultHttpContext { RequestServices = Services };
        http.Request.Method = "POST";
        http.Request.Path = UploadPath;
        http.Request.ContentType = $"multipart/form-data; boundary={Boundary}";
        http.Request.Body = body;
        var context = new ResourceExecutingContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()), [], []);
        var ran = false;

        await new ReadFormFirstAttribute().OnResourceExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult<ResourceExecutedContext>(null!);
        });

        return (context.Result, ran);
    }

    private static void AssertUnreadable(IActionResult? result, int status, string detail)
    {
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        Assert.Equal(["application/problem+json"], objectResult.ContentTypes);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(status, problem.Status);
        Assert.Equal("Upload unreadable", problem.Title);
        Assert.Equal(detail, problem.Detail);
        // The same shape as every other error from the API: type, instance and traceId.
        Assert.Equal(ExpectedType[status], problem.Type);
        Assert.Equal(UploadPath, problem.Instance);
        Assert.False(string.IsNullOrEmpty(problem.Extensions["traceId"] as string));
    }

    private static byte[] Start => Encoding.ASCII.GetBytes($"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.csv\"\r\n\r\nCount,Name\r\n");

    [Fact]
    public async Task A_stalled_upload_keeps_its_408_with_a_fixed_detail()
    {
        // Kestrel's minimum body data rate ends a stalled upload with this exception.
        var (result, ran) = await RunAsync(new FailingBody(Start, new BadHttpRequestException("Reading the request body timed out due to data arriving too slowly. See MinRequestBodyDataRate.", StatusCodes.Status408RequestTimeout)));

        Assert.False(ran);
        AssertUnreadable(result, 408, "The upload could not be read. Please try again.");
    }

    [Fact]
    public async Task A_body_that_ends_early_keeps_its_400_with_a_fixed_detail()
    {
        var (result, ran) = await RunAsync(new FailingBody(Start, new BadHttpRequestException("Unexpected end of request content.", StatusCodes.Status400BadRequest)));

        Assert.False(ran);
        AssertUnreadable(result, 400, "The upload could not be read. Please try again.");
    }

    [Fact]
    public async Task A_malformed_multipart_body_is_a_400_with_a_fixed_detail()
    {
        var body = new MemoryStream(Encoding.ASCII.GetBytes($"--{Boundary}\r\nnot a header line\r\n\r\nx\r\n--{Boundary}--\r\n"));

        var (result, ran) = await RunAsync(body);

        Assert.False(ran);
        AssertUnreadable(result, 400, "The upload could not be read. Please choose the file again.");
    }

    [Fact]
    public async Task A_body_that_stops_before_its_closing_boundary_is_a_400_with_a_fixed_detail()
    {
        // A complete request whose multipart body has no closing "--b--": the reader runs out
        // of stream and throws an IOException, which was a bare 500.
        var (result, ran) = await RunAsync(new MemoryStream(Start));

        Assert.False(ran);
        AssertUnreadable(result, 400, "The upload could not be read. Please choose the file again.");
    }

    [Fact]
    public async Task A_body_with_no_boundary_line_is_a_400_with_a_fixed_detail()
    {
        var (result, ran) = await RunAsync(new MemoryStream(Encoding.ASCII.GetBytes("garbage with no boundary at all\r\n")));

        Assert.False(ran);
        AssertUnreadable(result, 400, "The upload could not be read. Please choose the file again.");
    }

    [Fact]
    public async Task A_body_past_the_limit_goes_on_to_the_shared_413()
    {
        var tooLarge = new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);

        var thrown = await Assert.ThrowsAsync<BadHttpRequestException>(() => RunAsync(new FailingBody(Start, tooLarge)));

        Assert.Same(tooLarge, thrown);
    }

    [Fact]
    public async Task A_good_form_is_read_and_the_action_runs()
    {
        var body = new MemoryStream([.. Start, .. Encoding.ASCII.GetBytes($"--{Boundary}--\r\n")]);

        var (result, ran) = await RunAsync(body);

        Assert.True(ran);
        Assert.Null(result);
    }
}
