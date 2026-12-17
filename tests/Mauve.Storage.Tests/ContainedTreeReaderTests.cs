using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage.Tests;

public sealed class ContainedTreeReaderTests
{
    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-028")]
    public void Merged_copy_rejects_replacement_after_layer_selection()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var file = Path.Combine(directory, "file");
            File.WriteAllText(file, "before");
            using var root = Fs.OpenRootDirectory(directory);
            var reader = new ContainedLayeredTreeReader([root], "user.overlay.opaque");
            using var output = new MemoryStream();
            var error = Assert.Throws<StorageException>(() => reader.CopyFileNoLinks(
                "file", output, 100, CancellationToken.None, onSelected: () =>
                {
                    File.Move(file, Path.Combine(directory, "old"));
                    File.WriteAllText(file, "after");
                }));
            Assert.Equal(StorageErrorCodes.IoFailed, error.Code);
            Assert.Equal(0, output.Length);
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-021")]
    public void Contained_reads_follow_links_only_within_the_pinned_root()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var root = Path.Combine(directory, "root");
            _ = Directory.CreateDirectory(Path.Combine(root, "dir"));
            File.WriteAllText(Path.Combine(root, "dir", "file"), "inside");
            var outside = Path.Combine(directory, "outside");
            File.WriteAllText(outside, "outside");
            _ = File.CreateSymbolicLink(Path.Combine(root, "link"), "dir/file");
            _ = Directory.CreateSymbolicLink(Path.Combine(root, "directory-link"), "/dir");
            _ = File.CreateSymbolicLink(Path.Combine(root, "escape"), outside);
            _ = File.CreateSymbolicLink(Path.Combine(root, "relative-escape"), "../outside");
            _ = File.CreateSymbolicLink(Path.Combine(root, "loop-a"), "loop-b");
            _ = File.CreateSymbolicLink(Path.Combine(root, "loop-b"), "loop-a");

            using var descriptor = Fs.OpenRootDirectory(root);
            var link = ContainedTreeReader.Stat(descriptor, "link");
            _ = Assert.NotNull(link);
            Assert.True(link.Value.Metadata.IsSymlink);
            Assert.Equal("dir/file", link.Value.LinkTarget);
            Assert.Equal("inside"u8.ToArray(), ContainedTreeReader.ReadFile(descriptor, "link", 6));
            Assert.Equal("inside"u8.ToArray(), ContainedTreeReader.ReadFile(descriptor, "directory-link/file", 6));
            Assert.Null(ContainedTreeReader.Stat(descriptor, "missing"));
            Assert.Equal(StorageErrorCodes.NotFound, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ReadFile(descriptor, "escape", 100)).Code);
            Assert.Equal(StorageErrorCodes.NotFound, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ReadFile(descriptor, "relative-escape", 100)).Code);
            _ = Assert.Throws<StorageException>(() => ContainedTreeReader.ReadFile(descriptor, "loop-a", 100));
            Assert.Equal("outside", File.ReadAllText(outside));
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-021")]
    public void Contained_reads_reject_invalid_paths_special_files_and_size_overruns()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "file"), "content");
            using var descriptor = Fs.OpenRootDirectory(directory);
            Assert.Equal(0, LibC.MknodAt(descriptor.Value, "fifo", LibC.SIfIfo | 0x180, 0));

            foreach (var path in new[] { "../outside", "/absolute", "a//b", "a/../b", "\ud800", new string('a', 256) })
            {
                var error = Assert.Throws<StorageException>(() => ContainedTreeReader.Stat(descriptor, path));
                Assert.Equal(StorageErrorCodes.LayerRejected, error.Code);
            }

            Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ReadFile(descriptor, "fifo", 100)).Code);
            Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ReadFile(descriptor, "file", 6)).Code);
            Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ReadFile(descriptor, "file", -1)).Code);
            Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ReadFile(descriptor, "file", (16 * 1024 * 1024) + 1)).Code);
            Assert.Equal("content"u8.ToArray(), ContainedTreeReader.ReadFile(descriptor, "file", 7));
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-021")]
    public void Changed_or_replaced_pinned_files_fail_without_reading_the_replacement()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var file = Path.Combine(directory, "file");
            var outside = Path.Combine(directory, "outside");
            File.WriteAllText(outside, "secret");
            File.WriteAllText(file, "before");
            using var descriptor = Fs.OpenRootDirectory(directory);

            var changed = Assert.Throws<StorageException>(() => ContainedTreeReader.ReadFile(
                descriptor, "file", 100, () => File.WriteAllText(file, "after")));
            Assert.Equal(StorageErrorCodes.IoFailed, changed.Code);

            File.WriteAllText(file, "before");
            var replaced = Assert.Throws<StorageException>(() => ContainedTreeReader.ReadFile(
                descriptor, "file", 100, () =>
                {
                    File.Delete(file);
                    _ = File.CreateSymbolicLink(file, outside);
                }));
            Assert.Equal(StorageErrorCodes.IoFailed, replaced.Code);
            Assert.Equal("secret", File.ReadAllText(outside));
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-021")]
    public void Directory_listing_is_bounded_sorted_and_rejects_mutation()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "z"), "z");
            File.WriteAllText(Path.Combine(directory, "a"), "a");
            using var descriptor = Fs.OpenRootDirectory(directory);

            Assert.Collection(ContainedTreeReader.List(descriptor, "", 2),
                name => Assert.Equal("a", name),
                name => Assert.Equal("z", name));
            Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
                () => ContainedTreeReader.List(descriptor, "", 1)).Code);
            Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
                () => ContainedTreeReader.List(descriptor, "", 100_001)).Code);
            Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
                () => ContainedTreeReader.List(descriptor, "a", 2)).Code);
            var changed = Assert.Throws<StorageException>(() => ContainedTreeReader.List(
                descriptor, "", 3, () => File.WriteAllText(Path.Combine(directory, "new"), "new")));
            Assert.Equal(StorageErrorCodes.IoFailed, changed.Code);
            Assert.Equal("new", File.ReadAllText(Path.Combine(directory, "new")));
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-026")]
    public void Streamed_copy_rejects_links_special_files_and_limits_without_writing()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var child = Path.Combine(directory, "child");
            _ = Directory.CreateDirectory(child);
            File.WriteAllText(Path.Combine(child, "file"), "content");
            _ = File.CreateSymbolicLink(Path.Combine(directory, "link"), "child/file");
            _ = Directory.CreateSymbolicLink(Path.Combine(directory, "parent-link"), "child");
            using var descriptor = Fs.OpenRootDirectory(directory);
            Assert.Equal(0, LibC.MknodAt(descriptor.Value, "fifo", LibC.SIfIfo | 0x180, 0));
            using var output = new MemoryStream();

            foreach (var path in new[] { "link", "parent-link/file", "fifo" })
            {
                var error = Assert.Throws<StorageException>(
                    () => ContainedTreeReader.CopyFileNoLinks(descriptor, path, output, 100, CancellationToken.None));
                Assert.Equal(StorageErrorCodes.LayerRejected, error.Code);
                Assert.Equal(0, output.Length);
            }

            var tooSmall = Assert.Throws<StorageException>(
                () => ContainedTreeReader.CopyFileNoLinks(descriptor, "child/file", output, 6, CancellationToken.None));
            Assert.Equal(StorageErrorCodes.LimitExceeded, tooSmall.Code);
            Assert.Equal(0, output.Length);
            foreach (var limit in new[] { -1L, (32L * 1024 * 1024 * 1024) + 1 })
            {
                var invalidLimit = Assert.Throws<StorageException>(
                    () => ContainedTreeReader.CopyFileNoLinks(descriptor, "child/file", output, limit, CancellationToken.None));
                Assert.Equal(StorageErrorCodes.LimitExceeded, invalidLimit.Code);
            }

            var missing = Assert.Throws<StorageException>(
                () => ContainedTreeReader.CopyFileNoLinks(descriptor, "missing", output, 100, CancellationToken.None));
            Assert.Equal(StorageErrorCodes.NotFound, missing.Code);
            var invalidProc = Assert.Throws<StorageException>(
                () => ContainedTreeReader.CopyFileNoLinks(
                    descriptor, "child/file", output, 7, CancellationToken.None, descriptorDirectory: directory));
            Assert.Equal(StorageErrorCodes.IoFailed, invalidProc.Code);
            Assert.Equal(0, output.Length);
            Assert.Equal(7, ContainedTreeReader.CopyFileNoLinks(descriptor, "child/file", output, 7, CancellationToken.None));
            Assert.Equal("content"u8.ToArray(), output.ToArray());
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-026")]
    public void Streamed_copy_detects_mutation_and_observes_cancellation()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var file = Path.Combine(directory, "file");
            File.WriteAllText(file, "before");
            using var descriptor = Fs.OpenRootDirectory(directory);
            using var output = new MemoryStream();

            var changed = Assert.Throws<StorageException>(() => ContainedTreeReader.CopyFileNoLinks(
                descriptor, "file", output, 100, CancellationToken.None, () => File.WriteAllText(file, "after")));
            Assert.Equal(StorageErrorCodes.IoFailed, changed.Code);

            File.WriteAllText(file, "before");
            var outside = Path.Combine(directory, "outside");
            File.WriteAllText(outside, "secret");
            using var replacementOutput = new MemoryStream();
            var replaced = Assert.Throws<StorageException>(() => ContainedTreeReader.CopyFileNoLinks(
                descriptor, "file", replacementOutput, 100, CancellationToken.None, () =>
                {
                    File.Delete(file);
                    _ = File.CreateSymbolicLink(file, outside);
                }));
            Assert.Equal(StorageErrorCodes.IoFailed, replaced.Code);
            Assert.Equal("before"u8.ToArray(), replacementOutput.ToArray());

            File.Delete(file);
            File.WriteAllText(file, "before");
            using var cancellation = new CancellationTokenSource();
            using var cancelledOutput = new MemoryStream();
            _ = Assert.ThrowsAny<OperationCanceledException>(() => ContainedTreeReader.CopyFileNoLinks(
                descriptor, "file", cancelledOutput, 100, cancellation.Token, cancellation.Cancel));
            Assert.Equal(0, cancelledOutput.Length);

            File.WriteAllBytes(file, new byte[128 * 1024]);
            using var midCopyCancellation = new CancellationTokenSource();
            using var midCopyOutput = new CallbackWriteStream(midCopyCancellation.Cancel);
            _ = Assert.ThrowsAny<OperationCanceledException>(() => ContainedTreeReader.CopyFileNoLinks(
                descriptor, "file", midCopyOutput, 128 * 1024, midCopyCancellation.Token));
            Assert.Equal(64 * 1024, midCopyOutput.BytesWritten);
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-026")]
    public void Streamed_copy_accepts_files_larger_than_bounded_memory_reads()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var file = Path.Combine(directory, "large");
            using (var stream = File.Create(file))
            {
                stream.SetLength((16 * 1024 * 1024) + 1);
            }

            using var descriptor = Fs.OpenRootDirectory(directory);
            var size = new FileInfo(file).Length;
            Assert.Equal(size, ContainedTreeReader.CopyFileNoLinks(descriptor, "large", Stream.Null, size, CancellationToken.None));
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }

    [Fact]
    [Feature("FEAT-21")]
    [Requirement("FEAT-21-027")]
    public void No_link_inspection_rejects_parent_links_and_bounds_and_detects_changes()
    {
        var directory = TestStore.CreateDirectory();
        try
        {
            var child = Path.Combine(directory, "child");
            _ = Directory.CreateDirectory(child);
            File.WriteAllText(Path.Combine(child, "file"), "content");
            _ = File.CreateSymbolicLink(Path.Combine(child, "link"), "file");
            _ = Directory.CreateSymbolicLink(Path.Combine(directory, "parent-link"), "child");
            using var descriptor = Fs.OpenRootDirectory(directory);

            var link = ContainedTreeReader.StatNoLinks(descriptor, "child/link");
            _ = Assert.NotNull(link);
            Assert.True(link.Value.Metadata.IsSymlink);
            Assert.Null(ContainedTreeReader.StatNoLinks(descriptor, "missing"));
            Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
                () => ContainedTreeReader.StatNoLinks(descriptor, "parent-link/file")).Code);
            Assert.Equal(StorageErrorCodes.LayerRejected, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ListNoLinks(descriptor, "parent-link", 2)).Code);
            Assert.Equal(StorageErrorCodes.LimitExceeded, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ListNoLinks(descriptor, "child", 1)).Code);
            Assert.Collection(ContainedTreeReader.ListNoLinks(descriptor, "child", 2),
                name => Assert.Equal("file", name),
                name => Assert.Equal("link", name));
            Assert.Equal(StorageErrorCodes.IoFailed, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ListNoLinks(descriptor, "child", 3,
                    () => File.WriteAllText(Path.Combine(child, "new"), "new"))).Code);
            Assert.Equal(StorageErrorCodes.IoFailed, Assert.Throws<StorageException>(
                () => ContainedTreeReader.ListNoLinks(descriptor, "child", 3, descriptorDirectory: directory)).Code);
        }
        finally
        {
            TestStore.RemoveTree(directory);
        }
    }
}
