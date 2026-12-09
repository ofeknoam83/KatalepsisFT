namespace KatalepsisFT.Orbit.Host;

// The outcome types the copied request handlers return. In Katalepsis they come from the Application project;
// here they are part of Orbit, with the same names and members, so the handlers are unchanged.

public interface IRequestEvent { }

public sealed class ContentEvent<T>(T data) : IRequestEvent
{
    public T GetData() => data;
}

public sealed class NoContentEvent : IRequestEvent { }

public sealed class NotFoundEvent : IRequestEvent { }

public sealed class InvalidEvent(string? reason) : IRequestEvent
{
    public string? GetReason() => reason;
}

public sealed class ConflictEvent(string reason) : IRequestEvent
{
    public string GetReason() => reason;
}

public sealed class ForbidEvent(string reason) : IRequestEvent
{
    public string GetReason() => reason;
}
