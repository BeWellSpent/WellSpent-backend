using MediatR;
using WellSpent.Application.Abstractions;
using WellSpent.Domain.Abstractions;

namespace WellSpent.Application.Users.GetMe;

public sealed record GetMeQuery(Guid UserId) : IRequest<UserDto>;

public sealed class GetMeQueryHandler(IUserRepository users) : IRequestHandler<GetMeQuery, UserDto>
{
    public async Task<UserDto> Handle(GetMeQuery request, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(request.UserId, ct);
        return user.ToDto();
    }
}
