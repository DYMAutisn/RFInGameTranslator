using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

// Immutable, create-only profiles. Files inherit their parent directory's ACL; no private ACL is claimed.
// DPAPI CurrentUser protects only the key, not the payload or file name. Windows only; fails closed.
public static class ProfileStore
{
    private const int MaxPayloadBytes = 1024 * 1024;
    private const int MaxProtectedKeyBytes = 65536;
    private static readonly byte[] Magic = { 0x52, 0x46, 0x50, 0x01 };

    public sealed class Profile
    {
        public readonly string Payload;
        public readonly string ApiKey;
        internal Profile(string payload, string apiKey) { Payload = payload; ApiKey = apiKey; }
    }

    // name is a simple identifier, never a path. Returns the created file path.
    // Existing profiles are never replaced. To save a revision, choose a new name.
    public static string Create(string directory, string name, string payload, string apiKey)
    {
        string target = GetPath(directory, name);
        if (payload == null) throw new ArgumentNullException("payload");
        if (apiKey == null) throw new ArgumentNullException("apiKey");
        byte[] body = new UTF8Encoding(false, true).GetBytes(payload);
        byte[] key = new UTF8Encoding(false, true).GetBytes(apiKey);
        if (body.Length > MaxPayloadBytes || key.Length > MaxProtectedKeyBytes / 2)
            throw new ArgumentException("Profile data is too large.");
        byte[] encrypted = null;
        string temp = null;
        try
        {
            encrypted = Protect(key, false);
            if (encrypted.Length > MaxProtectedKeyBytes) throw new InvalidDataException("Protected key is too large.");
            Directory.CreateDirectory(directory);
            // Same-directory staging and a no-replace rename: never expose a partially written target.
            temp = Path.Combine(directory, ".rf-profile-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write(Magic);
                writer.Write(body.Length);
                writer.Write(encrypted.Length);
                writer.Write(body);
                writer.Write(encrypted);
                writer.Flush();
                stream.Flush();
            }
            File.Move(temp, target); // fails if target exists; no check-then-overwrite race
            temp = null;
            return target;
        }
        finally
        {
            Array.Clear(key, 0, key.Length);
            if (encrypted != null) Array.Clear(encrypted, 0, encrypted.Length);
            if (temp != null) { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }

    public static Profile Load(string directory, string name)
    {
        string path = GetPath(directory, name);
        using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (BinaryReader reader = new BinaryReader(stream))
        {
            byte[] magic = reader.ReadBytes(Magic.Length);
            if (magic.Length != Magic.Length) throw new InvalidDataException("Invalid profile header.");
            for (int i = 0; i < Magic.Length; i++) if (magic[i] != Magic[i]) throw new InvalidDataException("Invalid profile header.");
            int bodyLength = reader.ReadInt32();
            int keyLength = reader.ReadInt32();
            if (bodyLength < 0 || bodyLength > MaxPayloadBytes || keyLength <= 0 || keyLength > MaxProtectedKeyBytes || stream.Length - stream.Position != (long)bodyLength + keyLength)
                throw new InvalidDataException("Invalid profile length.");
            byte[] body = reader.ReadBytes(bodyLength);
            byte[] encrypted = reader.ReadBytes(keyLength);
            if (body.Length != bodyLength || encrypted.Length != keyLength) throw new InvalidDataException("Truncated profile.");
            byte[] key = null;
            try
            {
                key = Protect(encrypted, true);
                var utf8 = new UTF8Encoding(false, true);
                return new Profile(utf8.GetString(body), utf8.GetString(key));
            }
            finally
            {
                if (key != null) Array.Clear(key, 0, key.Length);
                Array.Clear(encrypted, 0, encrypted.Length);
            }
        }
    }

    private static string GetPath(string directory, string name)
    {
        if (String.IsNullOrEmpty(directory)) throw new ArgumentException("A directory is required.", "directory");
        if (String.IsNullOrEmpty(name) || name.Length > 100) throw new ArgumentException("Invalid profile name.", "name");
        // Restrict names to a portable set and exclude reserved Windows device names.
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                throw new ArgumentException("Profile name must contain only ASCII letters, digits, hyphen, or underscore.", "name");
        }
        string upper = name.ToUpperInvariant();
        if (upper == "CON" || upper == "PRN" || upper == "AUX" || upper == "NUL" ||
            (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)) && upper[3] >= '1' && upper[3] <= '9'))
            throw new ArgumentException("Reserved profile name.", "name");
        return Path.Combine(directory, name + ".rfprofile");
    }

    // Reflection avoids a hard build-time dependency on System.Security's optional DPAPI API.
    // Availability is tested at invocation, not inferred from the Mono version.
    private static byte[] Protect(byte[] data, bool decrypt)
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            throw new PlatformNotSupportedException("Profile key protection requires Windows DPAPI.");
        Type protectedData = Type.GetType("System.Security.Cryptography.ProtectedData, System.Security", false);
        Type scope = Type.GetType("System.Security.Cryptography.DataProtectionScope, System.Security", false);
        if (protectedData == null || scope == null)
        {
            // .NET Framework may require the strong assembly identity for on-demand loading.
            const string identity = ", System.Security, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a";
            protectedData = Type.GetType("System.Security.Cryptography.ProtectedData" + identity, false);
            scope = Type.GetType("System.Security.Cryptography.DataProtectionScope" + identity, false);
        }
        if (protectedData == null || scope == null)
            throw new PlatformNotSupportedException("ProtectedData is unavailable in this Unity/Mono runtime.");
        MethodInfo method = protectedData.GetMethod(decrypt ? "Unprotect" : "Protect", new Type[] { typeof(byte[]), typeof(byte[]), scope });
        if (method == null) throw new PlatformNotSupportedException("ProtectedData method is unavailable in this Unity/Mono runtime.");
        try { return (byte[])method.Invoke(null, new object[] { data, null, Enum.Parse(scope, "CurrentUser") }); }
        catch (TargetInvocationException ex)
        {
            throw new CryptographicException("Windows DPAPI failed; no plaintext fallback was used.", ex.InnerException ?? ex);
        }
    }
}
