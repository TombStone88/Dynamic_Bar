using System;
using System.IO;
using DynamicIsland.App.Services;
using Xunit;

namespace DynamicIsland.Tests
{
    public class LocalSendSecurityTests
    {
        [Fact]
        public void Fingerprint_Is64CharHex()
        {
            string fp = LocalSendSecurity.Fingerprint;
            Assert.NotNull(fp);
            Assert.Equal(64, fp.Length);
            foreach (char c in fp)
            {
                Assert.True(Uri.IsHexDigit(c));
            }
        }

        [Theory]
        [InlineData("../../evil.exe", "evil.exe")]
        [InlineData(@"..\..\..\Windows\System32\calc.exe", "calc.exe")]
        [InlineData("normal_file.txt", "normal_file.txt")]
        [InlineData("file with spaces.png", "file with spaces.png")]
        [InlineData("folder/nested/sub/document.pdf", "document.pdf")]
        [InlineData("", "file_")]
        public void SanitizeFileName_StripsDirectoryTraversal(string input, string expectedStartsWith)
        {
            string sanitized = LocalSendSecurity.SanitizeFileName(input);
            Assert.StartsWith(expectedStartsWith, sanitized);
            Assert.DoesNotContain("/", sanitized);
            Assert.DoesNotContain("\\", sanitized);
            Assert.DoesNotContain("..", sanitized);
        }

        [Fact]
        public void GetSafeDestinationPath_HandlesCollision()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "DI_Test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                string path1 = LocalSendSecurity.GetSafeDestinationPath(tempDir, "sample.txt");
                File.WriteAllText(path1, "hello");

                string path2 = LocalSendSecurity.GetSafeDestinationPath(tempDir, "sample.txt");
                Assert.NotEqual(path1, path2);
                Assert.Equal(Path.Combine(tempDir, "sample (1).txt"), path2);

                File.WriteAllText(path2, "world");

                string path3 = LocalSendSecurity.GetSafeDestinationPath(tempDir, "sample.txt");
                Assert.Equal(Path.Combine(tempDir, "sample (2).txt"), path3);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }
    }
}
