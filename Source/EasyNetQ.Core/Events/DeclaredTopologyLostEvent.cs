namespace EasyNetQ.Events;

/// <summary>
///     This event is raised when declared exchanges may no longer exist: the producer connection was lost, or the
///     broker reported a missing exchange. Whoever remembers declared exchanges has to declare them again
/// </summary>
/// <param name="Reason">The broker's report of a missing exchange; null if the connection was lost</param>
internal readonly record struct DeclaredTopologyLostEvent(string? Reason);
