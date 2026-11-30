using BlueMail.Infrastructure.Configuration;
using MediatR;

namespace BlueMail.Application.Common;

/// <summary>
/// A command about accounts, not mail: people, their passwords, addresses, sessions and app passwords. With BlueID these belong
/// to BlueID (docs/00 D37 decision 2): BlueMail refuses them and the web app links to the BlueID portal instead.
/// </summary>
public interface IIdentityCommand;

public sealed class IdentityCommandGuard<TRequest, TResponse>(BlueIdSettings? blueId = null) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) =>
        request is IIdentityCommand && blueId?.Enabled == true ? throw AppException.Conflict("managed_by_blueid") : next(cancellationToken);
}
