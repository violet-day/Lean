/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 *
*/

using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using NUnit.Framework;
using Path = System.IO.Path;
using System.Threading.Tasks;
using QuantConnect.Interfaces;
using QuantConnect.Lean.Engine.DataFeeds;

namespace QuantConnect.Tests.Engine.DataCacheProviders
{
    [TestFixture]
    public class ZipDataCacheProviderTests : DataCacheProviderTests
    {
        private readonly string _tempZipFileEntry = Path.GetTempFileName().Replace(".tmp", ".zip", StringComparison.InvariantCulture) + "#testEntry.csv";
        private readonly Random _random = new Random();

        public override IDataCacheProvider CreateDataCacheProvider()
        {
            return new ZipDataCacheProvider(TestGlobals.DataProvider);
        }

        [Test]
        public void MultiThreadReadWriteTest()
        {
            var dataCacheProvider = new ZipDataCacheProvider(TestGlobals.DataProvider, cacheTimer: 0.1);

            Parallel.For(0, 100, (i) =>
            {
                var data = new byte[300];
                _random.NextBytes(data);

                ReadAndWrite(dataCacheProvider, data);
            });

            dataCacheProvider.Dispose();
        }

        [Test]
        public void StoreFailsCorruptedFile()
        {
            var dataCacheProvider = new ZipDataCacheProvider(TestGlobals.DataProvider, cacheTimer: 0.1);

            var tempZipFileEntry = Path.GetTempFileName().Replace(".tmp", ".zip", StringComparison.InvariantCulture);

            var data = new byte[300];
            _random.NextBytes(data);

            File.WriteAllText(tempZipFileEntry, "corrupted zip");

            Assert.Throws<InvalidOperationException>(() => dataCacheProvider.Store(tempZipFileEntry + "#testEntry.csv", data));
            dataCacheProvider.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DownloadsMissingZipMemberAndRefreshesCachedArchive(bool archiveAlreadyExists)
        {
            var temporaryDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporaryDirectory);
            var archivePath = Path.Combine(temporaryDirectory, "contracts.zip");
            const string existingMember = "existing.csv";
            const string requestedMember = "requested.csv";
            try
            {
                if (archiveAlreadyExists)
                {
                    using var existingArchive = new ZipArchive(
                        File.Create(archivePath), ZipArchiveMode.Create);
                    using var writer = new StreamWriter(existingArchive.CreateEntry(existingMember).Open());
                    writer.Write("existing");
                }

                var dataProvider = new SimulatedMissingEntryProvider();
                using var cacheProvider = new ZipDataCacheProvider(dataProvider);
                using var result = cacheProvider.Fetch(archivePath + "#" + requestedMember);
                Assert.IsNotNull(result);
                using var reader = new StreamReader(result);
                Assert.AreEqual("downloaded", reader.ReadToEnd());
                Assert.AreEqual(1, dataProvider.DownloadCount);
                if (archiveAlreadyExists)
                {
                    using var savedArchive = System.IO.Compression.ZipFile.OpenRead(archivePath);
                    Assert.IsNotNull(savedArchive.GetEntry(existingMember));
                }
            }
            finally
            {
                Directory.Delete(temporaryDirectory, recursive: true);
            }
        }

        private sealed class SimulatedMissingEntryProvider : DefaultDataProvider, IMissingZipEntryDataProvider
        {
            public int DownloadCount { get; private set; }

            public bool TryDownloadMissingZipEntry(string archivePath, string entryName)
            {
                DownloadCount++;
                var stagedPath = archivePath + ".staged";
                using (var stagedArchive = new ZipArchive(
                    File.Create(stagedPath), ZipArchiveMode.Create))
                {
                    if (File.Exists(archivePath))
                    {
                        using var existingArchive = System.IO.Compression.ZipFile.OpenRead(archivePath);
                        foreach (var existingEntry in existingArchive.Entries)
                        {
                            using var source = existingEntry.Open();
                            using var destination = stagedArchive.CreateEntry(existingEntry.FullName).Open();
                            source.CopyTo(destination);
                        }
                    }
                    using var writer = new StreamWriter(
                        stagedArchive.CreateEntry(entryName).Open(), Encoding.UTF8);
                    writer.Write("downloaded");
                }
                File.Move(stagedPath, archivePath, overwrite: true);
                return true;
            }
        }

        private void ReadAndWrite(IDataCacheProvider dataCacheProvider, byte[] data)
        {
            dataCacheProvider.Fetch(_tempZipFileEntry);
            dataCacheProvider.Store(_tempZipFileEntry, data);
        }
    }
}
