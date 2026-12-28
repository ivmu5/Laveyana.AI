using System.Runtime.CompilerServices;
using Laveyana.AI.IPC;

// Preserve the public desktop contract when the shared DTOs are loaded by older consumers.
[assembly: TypeForwardedTo(typeof(AiTaskIpcOperation))]
[assembly: TypeForwardedTo(typeof(AiTaskIpcCommand))]
[assembly: TypeForwardedTo(typeof(AiTaskIpcResult))]
