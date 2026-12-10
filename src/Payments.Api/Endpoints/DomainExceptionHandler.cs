using Microsoft.AspNetCore.Diagnostics;
using Payments.Api.Domain;
using Payments.Api.Infrastructure;

namespace Payments.Api.Endpoints;

public sealed class DomainExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            PaymentNotFoundException => (StatusCodes.Status404NotFound, "Payment not found"),
            InvalidPaymentTransitionException => (StatusCodes.Status409Conflict, "Invalid payment state transition"),
            ConcurrencyException => (StatusCodes.Status409Conflict, "Concurrent modification"),
            _ => (0, "")
        };

        if (status == 0)
        {
            return false;
        }

        httpContext.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = { Status = status, Title = title, Detail = exception.Message }
        });
    }
}
