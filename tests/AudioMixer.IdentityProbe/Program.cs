using System.IO.Pipes;
using AudioMixer.Helper;

// Cold-process probe for the helper's client identity check. Serves one connection on the pipe named in args[0], reads
// one byte, then prints the client SID that ImpersonationClientIdentity reads ("sid=<value>" or "sid=null").
// Nothing here touches WindowsIdentity (or loads its dependencies) before the check, exactly like the real service, so
// anything the check does while impersonating at Identification level runs cold.
if (args.Length != 1) return 2;
using var pipe = new NamedPipeServerStream(args[0], PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
Console.Out.WriteLine("ready");
Console.Out.Flush();
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
await pipe.WaitForConnectionAsync(cts.Token);
var b = new byte[1];
await pipe.ReadAsync(b, cts.Token);
var sid = new ImpersonationClientIdentity().GetClientSid(pipe);
Console.Out.WriteLine("sid=" + (sid?.Value ?? "null"));
return 0;
