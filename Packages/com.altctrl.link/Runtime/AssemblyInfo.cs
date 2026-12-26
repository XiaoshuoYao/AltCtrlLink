using System.Runtime.CompilerServices;

// The seq filter and the value-copy path are internal on purpose: they are driven by
// SessionService, never by game code. They are also exactly the parts most worth testing
// (uint32 wraparound, the shared scratch buffer), so the test assembly gets to see them.
[assembly: InternalsVisibleTo("AltCtrl.Link.Tests")]
[assembly: InternalsVisibleTo("RES.AltCtrl.InputSystem.Tests")]
