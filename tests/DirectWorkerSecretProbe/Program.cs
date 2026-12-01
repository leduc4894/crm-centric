using System.Security.Cryptography;
using Platform.Infrastructure.Secrets;

if (args.Length!=2 || args[1] is not ("allow" or "reject")) return 2;
try
{
    var value=DirectWorkerSecretFile.Read(args[0]);
    CryptographicOperations.ZeroMemory(value);
    return args[1]=="allow" ? 0 : 1;
}
catch (UnauthorizedAccessException) { return args[1]=="reject" ? 0 : 1; }
catch { return 2; }
