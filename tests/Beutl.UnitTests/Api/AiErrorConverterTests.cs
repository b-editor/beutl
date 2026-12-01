using System.Diagnostics;
using System.Net;
using System.Text;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using Refit;

namespace Beutl.UnitTests.Api;

[TestFixture]
public sealed class AiErrorConverterTests
{
    [TestCase("authenticationIsRequired", typeof(AuthenticationRequiredException))]
    [TestCase("aiPlanRequired", typeof(AiPlanRequiredException))]
    [TestCase("aiUsageLimitExceeded", typeof(AiUsageLimitExceededException))]
    [TestCase("fileIsTooLarge", typeof(AiFileTooLargeException))]
    [TestCase("aiProviderError", typeof(AiProviderErrorException))]
    [TestCase("aiJobNotFound", typeof(AiJobNotFoundException))]
    [TestCase("aiJobIsActive", typeof(AiJobIsActiveException))]
    [TestCase("aiJobLimitReached", typeof(AiJobLimitReachedException))]
    [TestCase("aiRequestInProgress", typeof(AiRequestInProgressException))]
    [TestCase("aiRequestWasDeleted", typeof(AiRequestWasDeletedException))]
    [TestCase("aiRequestChanged", typeof(AiRequestChangedException))]
    [TestCase("aiModelDoesNotSupportRequest", typeof(AiModelDoesNotSupportRequestException))]
    [TestCase("aiModelUnavailable", typeof(AiModelUnavailableException))]
    [TestCase("aiResultUnavailable", typeof(AiResultUnavailableException))]
    public async Task ConvertAsync_MapsEveryKnownAiError(
        string errorCode,
        Type expectedType)
    {
        ApiException source = await CreateApiException($$"""
            {
              "error_code": "{{errorCode}}",
              "message": "Server message",
              "documentation_url": null
            }
            """);
        using var activity = new Activity("test").Start();

        AiException result = await AiErrorConverter.ConvertAsync(source, activity);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.TypeOf(expectedType));
            Assert.That(result.InnerException, Is.SameAs(source));
            Assert.That(activity.Status, Is.EqualTo(ActivityStatusCode.Error));
            if (result is AuthenticationRequiredException authentication)
            {
                Assert.That(
                    authentication.CurrentAttemptReservationIsKnownAbsent,
                    Is.True);
            }
        }
    }

    [TestCase("unknown")]
    [TestCase("doNotHavePermissions")]
    [TestCase("futureAiError")]
    public async Task ConvertAsync_UsesServerMessageForUnmappedCodes(string errorCode)
    {
        ApiException source = await CreateApiException($$"""
            {
              "error_code": "{{errorCode}}",
              "message": "A safe server message",
              "documentation_url": null
            }
            """);

        AiException result = await AiErrorConverter.ConvertAsync(source, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.TypeOf<AiException>());
            Assert.That(result.Message, Is.EqualTo("A safe server message"));
            Assert.That(result.InnerException, Is.SameAs(source));
        }
    }

    [TestCase("{not-json")]
    public async Task ConvertAsync_MalformedOrUnknownPayloadPreservesApiException(
        string content)
    {
        ApiException source = await CreateApiException(content);

        AiException result = await AiErrorConverter.ConvertAsync(source, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.TypeOf<AiException>());
            Assert.That(result.InnerException, Is.SameAs(source));
            Assert.That(result.Data[nameof(Exception)], Is.Null);
            Assert.That(result.Data["parseException"], Is.InstanceOf<Exception>());
        }
    }

    [Test]
    public async Task ConvertAsync_EmptyPayloadAtBodyLimitMapsFromHttpStatus()
    {
        ApiException source = await CreateApiException(
            string.Empty,
            HttpStatusCode.RequestEntityTooLarge);

        AiException result = await AiErrorConverter.ConvertAsync(source, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.TypeOf<AiFileTooLargeException>());
            Assert.That(result.InnerException, Is.SameAs(source));
        }
    }

    [Test]
    public void Convert_StreamingAuthenticationRefusalMarksCurrentReservationAbsent()
    {
        AiException result = AiErrorConverter.Convert(
            (int)HttpStatusCode.InternalServerError,
            new ApiErrorResponse
            {
                ErrorCode = ApiErrorCode.AuthenticationIsRequired,
                Message = "Sign in again.",
                DocumentationUrl = null,
            },
            innerException: null);

        Assert.That(result, Is.TypeOf<AuthenticationRequiredException>());
        Assert.That(
            ((AuthenticationRequiredException)result).CurrentAttemptReservationIsKnownAbsent,
            Is.True);
    }

    private static async Task<ApiException> CreateApiException(
        string content,
        HttpStatusCode statusCode = HttpStatusCode.BadRequest)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://beutl.beditor.net/api/v3/ai/images");
        using var response = new HttpResponseMessage(statusCode)
        {
            RequestMessage = request,
            Content = new StringContent(content, Encoding.UTF8, "application/json"),
        };
        return await ApiException.Create(
            request,
            HttpMethod.Post,
            response,
            BeutlApiApplication.RefitSettings);
    }
}
