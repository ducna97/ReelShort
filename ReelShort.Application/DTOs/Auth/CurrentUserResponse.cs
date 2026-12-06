namespace ReelShort.Application.DTOs.Auth;

public class CurrentUserResponse
{
    public Guid Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string AvatarUrl { get; set; } = string.Empty;
}
