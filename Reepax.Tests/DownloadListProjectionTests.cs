using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace Reepax.Tests;

public partial class DownloadListVirtualizationTests
{
    private readonly ITestOutputHelper _projectionOutput;

    public DownloadListVirtualizationTests(ITestOutputHelper output) => _projectionOutput = output;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PackageDrag_ClipsVisibleSelectionAndKeepsHiddenSelectionInPlace(bool statusFilter, bool revealBeforeDrop)
    {
        RunInSta(() =>
        {
            var model = new MainViewModel();
            var previous = model.Packages.ToArray();
            var previousFilter = model.SelectedStatusFilter;
            string directory = Directory.CreateTempSubdirectory("PackageDrag_").FullName;
            var hidden = CreateDragPackage("Hidden", DownloadStatus.Completed);
            var source = CreateDragPackage("Visible source");
            var peer = CreateDragPackage("Visible peer");
            var target = CreateDragPackage("Visible target");
            try
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = DownloadStatusFilter.All;
                foreach (var package in new[] { hidden, source, peer, target }) model.Packages.Add(package);
                model.SelectPackageFromPointer(source, controlPressed: false, wasSelected: false);
                model.SelectPackageFromPointer(peer, controlPressed: true, wasSelected: false);
                model.SelectPackageFromPointer(hidden, controlPressed: true, wasSelected: false);
                if (statusFilter)
                    model.SelectedStatusFilter = DownloadStatusFilter.Paused;
                else
                    model.SearchFilterText = "Visible";

                Assert.DoesNotContain(hidden, model.RootPackages);
                model.SelectPackageFromPointer(source, controlPressed: false, wasSelected: true);
                var dragged = MainWindow.GetPackageDragSelection(model, source);
                var action = MainWindow.CalculatePackageDropAction(source, target, 15, 30);
                Assert.Equal(PackageDropAction.Clip, action);
                var dispatcher = Dispatcher.CurrentDispatcher;
                MainWindow.QueuePackageDrop(dispatcher, model, source, dragged, target, action);
                Assert.Empty(target.ClippedPackages);
                if (revealBeforeDrop)
                {
                    model.ClearSearchFilter();
                    model.SelectedStatusFilter = DownloadStatusFilter.All;
                }
                dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                Assert.Equal(new[] { source, peer }, target.ClippedPackages);
                Assert.Null(hidden.ParentPackageId);
                Assert.True(hidden.IsSelected);
                Assert.True(source.IsSelected);
                Assert.True(peer.IsSelected);
                Assert.Equal(new[] { hidden, target, source, peer }, model.Packages);

                model.ClearSearchFilter();
                model.SelectedStatusFilter = DownloadStatusFilter.All;
                Assert.Equal(new[] { hidden, target }, model.RootPackages);
                using var storage = new DownloadPersistenceService(Path.Combine(directory, "downloads.json"));
                storage.SaveDownloads(model.Packages, sync: true);
                var restored = storage.LoadDownloads();
                Assert.Equal(model.Packages.Select(package => package.Id), restored.Select(package => package.Id));
                Assert.Null(restored[0].ParentPackageId);
                Assert.All(restored.Skip(2), package => Assert.Equal(restored[1].Id, package.ParentPackageId));
            }
            finally
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = previousFilter;
                foreach (var package in previous) model.Packages.Add(package);
                Directory.Delete(directory, recursive: true);
            }
        });
    }

    [Theory]
    [InlineData("participant", false, PackageDropAction.Clip)]
    [InlineData("participant status", false, PackageDropAction.Clip)]
    [InlineData("source", false, PackageDropAction.Clip)]
    [InlineData("target", false, PackageDropAction.Clip)]
    [InlineData("target", true, PackageDropAction.Clip)]
    [InlineData("target", false, PackageDropAction.InsertAfter)]
    [InlineData("source", false, PackageDropAction.None)]
    public void PackageDrag_RevalidatesOriginalRowsInDeferredDrop(string changedRow, bool remove, PackageDropAction action)
    {
        RunInSta(() =>
        {
            var model = new MainViewModel();
            var previous = model.Packages.ToArray();
            var previousFilter = model.SelectedStatusFilter;
            var source = CreateDragPackage(changedRow == "source" ? "Source" : "Visible source");
            bool participantChangedStatus = changedRow == "participant status";
            bool participantChanged = changedRow == "participant" || participantChangedStatus;
            var peer = CreateDragPackage(participantChanged ? "Peer" : "Visible peer");
            var target = CreateDragPackage(changedRow == "target" ? "Target" : "Visible target");
            var changedPackage = changedRow switch
            {
                "source" => source,
                "participant" => peer,
                "participant status" => peer,
                _ => target
            };
            try
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = DownloadStatusFilter.All;
                foreach (var package in new[] { peer, source, target }) model.Packages.Add(package);
                if (participantChangedStatus) model.SelectedStatusFilter = DownloadStatusFilter.Paused;
                source.IsSelected = peer.IsSelected = true;
                var dragged = MainWindow.GetPackageDragSelection(model, source);
                var dispatcher = Dispatcher.CurrentDispatcher;
                MainWindow.QueuePackageDrop(dispatcher, model, source, dragged,
                    action == PackageDropAction.None ? null : target, action);
                if (participantChangedStatus)
                {
                    model.IsDownloadDragInProgress = true;
                    peer.Items[0].Status = DownloadStatus.Completed;
                    model.RecalculateGlobalStats();
                    model.IsDownloadDragInProgress = false;
                    Assert.Contains(peer, model.RootPackages);
                }
                else if (remove)
                    model.Packages.Remove(changedPackage);
                else
                    model.SearchFilterText = "Visible";
                if (!participantChangedStatus) Assert.DoesNotContain(changedPackage, model.RootPackages);
                var before = model.Packages.ToArray();
                dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                model.ClearSearchFilter();

                if (participantChanged)
                {
                    Assert.Same(source, Assert.Single(target.ClippedPackages));
                    Assert.Equal(target.Id, source.ParentPackageId);
                    Assert.Equal(new[] { peer, target, source }, model.Packages);
                }
                else
                {
                    Assert.Empty(target.ClippedPackages);
                    Assert.Null(source.ParentPackageId);
                    Assert.Equal(before, model.Packages);
                }
                Assert.Null(peer.ParentPackageId);
                Assert.True(source.IsSelected);
                Assert.True(peer.IsSelected);
            }
            finally
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = previousFilter;
                foreach (var package in previous) model.Packages.Add(package);
            }
        });
    }

    [Theory]
    [InlineData("ABC", "AB", "C", PackageDropAction.InsertAfter, "CAB", false)]
    [InlineData("CAB", "BA", "C", PackageDropAction.InsertBefore, "ABC", false)]
    [InlineData("ABCD", "AC", null, PackageDropAction.None, "BDAC", false)]
    [InlineData("DCBA", "AC", "D", PackageDropAction.InsertBefore, "BACD", true)]
    [InlineData("DCBA", "A", "C", PackageDropAction.InsertAfter, "BCAD", true)]
    public void PackageDrag_ReordersClippedSiblingsInVisibleOrderAcrossReload(string initial, string selection,
        string? targetName, PackageDropAction action, string expected, bool sorted)
    {
        RunInSta(() =>
        {
            var model = new MainViewModel();
            var previous = model.Packages.ToArray();
            var filter = model.SelectedStatusFilter;
            var directory = Directory.CreateTempSubdirectory("SiblingDrop_");
            var view = new DownloadListView();
            try
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = DownloadStatusFilter.All;
                var parent = CreateDragPackage("Visible parent");
                var other = CreateDragPackage("Other");
                var children = initial.ToDictionary(key => key, key => CreateDragPackage(key.ToString()));
                model.Packages.Add(parent);
                foreach (var child in children.Values)
                {
                    model.Packages.Add(child);
                    model.ClipPackage(child, parent);
                }
                model.Packages.Add(other);
                if (sorted) model.ToggleColumnSort("Name");
                view.Packages = model.RootPackages;

                var source = children[selection[0]];
                foreach (char key in selection)
                    model.SelectPackageFromPointer(children[key], controlPressed: key != selection[0], wasSelected: false);
                other.IsSelected = sorted;
                model.SelectPackageFromPointer(source, controlPressed: false, wasSelected: true);
                var dragged = MainWindow.GetPackageDragSelection(model, source);
                Assert.Equal(sorted, dragged.Contains(other));
                Assert.Equal(selection.Length, dragged.Count(p => p.IsClipped));
                var target = targetName == null ? null : children[targetName[0]];
                var drop = MainWindow.CalculatePackageDropAction(source, target,
                    action == PackageDropAction.InsertBefore ? 5 : 25, 30);
                Assert.Equal(action, drop);
                var dispatcher = Dispatcher.CurrentDispatcher;
                MainWindow.QueuePackageDrop(dispatcher, model, source, dragged, target, drop);
                model.SearchFilterText = "Visible parent";
                Assert.DoesNotContain(other, model.RootPackages);
                dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                var ordered = expected.Select(key => children[key]).ToArray();
                Assert.Equal(ordered, parent.ClippedPackages);
                Assert.Equal(ordered.Prepend(parent), view.Items.Cast<DownloadListRow>()
                    .Select(row => row.Model).OfType<DownloadPackage>());
                Assert.Equal(ordered.Prepend(parent).Append(other), model.Packages);
                Assert.All(children, pair => Assert.Equal(selection.Contains(pair.Key), pair.Value.IsSelected));
                Assert.Equal(sorted, other.IsSelected);
                Assert.All(ordered, child => Assert.Equal(parent.Id, child.ParentPackageId));
                Assert.Null(model.SortColumn);
                Assert.Null(model.SortDirection);

                model.ToggleColumnSort("Name");
                model.ClearColumnSort();
                Assert.Equal(ordered, parent.ClippedPackages);

                using var storage = new DownloadPersistenceService(Path.Combine(directory.FullName, "downloads.json"));
                storage.SaveDownloads(model.Packages, sync: true);
                var restored = storage.LoadDownloads();
                Assert.Equal(model.Packages.Select(p => p.Id), restored.Select(p => p.Id));
                Assert.Equal(ordered.Select(p => p.Id), restored[0].ClippedPackages.Select(p => p.Id));
                Assert.All(restored[0].ClippedPackages, child => Assert.Equal(parent.Id, child.ParentPackageId));
                Assert.Null(restored[^1].ParentPackageId);
            }
            finally
            {
                view.Packages = null;
                model.ClearSearchFilter();
                model.Packages.Clear();
                model.SelectedStatusFilter = filter;
                foreach (var package in previous) model.Packages.Add(package);
                directory.Delete(true);
            }
        });
    }

    [Theory]
    [InlineData(PackageDropAction.InsertBefore, true)]
    [InlineData(PackageDropAction.InsertAfter, true)]
    [InlineData(PackageDropAction.None, true)]
    [InlineData(PackageDropAction.InsertAfter, false)]
    public void PackageDrag_MovesWholeParentsButRejectsMixedRootAndChildMoves(PackageDropAction action, bool mixed)
    {
        RunInSta(() =>
        {
            var model = new MainViewModel();
            var previous = model.Packages.ToArray();
            var filter = model.SelectedStatusFilter;
            try
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = DownloadStatusFilter.All;
                var parent = CreateDragPackage("Parent");
                var child = CreateDragPackage("Child");
                var root = CreateDragPackage("Root");
                var target = CreateDragPackage("Target");
                var original = new[] { root, parent, child, target };
                foreach (var package in original) model.Packages.Add(package);
                model.ClipPackage(child, parent);
                var source = mixed ? child : parent;
                root.IsSelected = source.IsSelected = true;
                var dispatcher = Dispatcher.CurrentDispatcher;
                MainWindow.QueuePackageDrop(dispatcher, model, source, MainWindow.GetPackageDragSelection(model, source),
                    action == PackageDropAction.None ? null : target, action);
                dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

                Assert.Equal(mixed ? original : [target, root, parent, child], model.Packages);
                Assert.Equal(mixed ? new[] { root, parent, target } : [target, root, parent], model.RootPackages);
                Assert.Same(child, Assert.Single(parent.ClippedPackages));
                Assert.Equal(parent.Id, child.ParentPackageId);
                Assert.True(root.IsSelected && source.IsSelected);
            }
            finally
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = filter;
                foreach (var package in previous) model.Packages.Add(package);
            }
        });
    }

    private static DownloadPackage CreateDragPackage(string name, DownloadStatus status = DownloadStatus.Paused)
    {
        var package = new DownloadPackage { Name = name, AutoPar2Repair = false };
        package.Items.Add(new DownloadItem { PackageId = package.Id, FileName = "payload.bin", Status = status, TotalBytes = 10 });
        return package;
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("child")]
    [InlineData("mixed")]
    [InlineData("completed")]
    public void Removal_ClippedRowsMatchReloadWithoutPromotingDeletedChildren(string mode)
    {
        RunInSta(() =>
        {
            var model = new MainViewModel();
            var previous = model.Packages.ToArray();
            var filter = model.SelectedStatusFilter;
            var directory = Directory.CreateTempSubdirectory("ClippedRemoval_");
            var view = new DownloadListView();
            var promoted = new List<DownloadPackage>();
            void TrackRoots(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (args.NewItems != null) promoted.AddRange(args.NewItems.Cast<DownloadPackage>());
            }
            try
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = DownloadStatusFilter.All;
                var parent = Add("Visible parent", "parent.bin", true);
                var child = Add("Visible Z", "child.bin", true);
                var hidden = Add("Other", "other.bin", false);
                var kept = Add("Visible A", "kept.bin", false);
                foreach (var package in new[] { child, hidden, kept }) model.ClipPackage(package, parent);
                model.SearchFilterText = "Visible";
                model.ToggleColumnSort("Name");
                model.ExpandAll();
                view.Packages = model.RootPackages;
                Assert.Equal(new[] { parent, hidden, kept, child }.SelectMany(p => new[] { p.Id, p.Items[0].Id }), Rows());
                var parentFile = parent.Items[0];
                var childFile = child.Items[0];
                model.RootPackages.CollectionChanged += TrackRoots;
                model.CleanupConfirmationOverride = _ => (true, mode != "parent", false);
                model.DiskCleanupRunner = scan => { scan(); return Task.CompletedTask; };
                if (mode == "mixed")
                {
                    model.SelectItemFromPointer(parentFile, controlPressed: false, wasSelected: false);
                    model.SelectPackageFromPointer(child, controlPressed: true, wasSelected: false);
                    model.DeleteSelected().GetAwaiter().GetResult();
                    Assert.Null(model.SelectedItem);
                    Assert.Null(model.SelectedPackage);
                }
                else
                {
                    model.SelectItemFromPointer(kept.Items[0], controlPressed: false, wasSelected: false);
                    if (mode == "completed") model.ClearCompleted();
                    else model.DeleteFromDownloadListAsync(contextItem: mode == "parent" ? parentFile : childFile)
                        .GetAwaiter().GetResult();
                    Assert.Same(kept.Items[0], model.SelectedItem);
                    Assert.True(kept.Items[0].IsSelected);
                }

                DownloadPackage[] expected = mode switch
                {
                    "parent" => [kept, child],
                    "child" => [parent, hidden, kept],
                    _ => [kept]
                };
                var expectedRows = expected.SelectMany(package => new[] { package.Id, package.Items.Single().Id }).ToArray();
                Assert.Equal(expectedRows, Rows());
                if (mode != "parent") Assert.DoesNotContain(child, promoted);
                Assert.Equal(mode == "child" ? new[] { hidden, kept } : [], parent.ClippedPackages);
                Assert.Equal(mode == "child" ? parent.Id : (Guid?)null, hidden.ParentPackageId);
                Assert.Equal(mode == "child" ? parent.Name : null, hidden.ParentPackageName);
                Assert.Contains(hidden, model.Packages);
                Assert.Equal(mode != "mixed", File.Exists(parentFile.SaveFilePath));
                Assert.Equal(mode is "parent" or "completed", File.Exists(childFile.SaveFilePath));
                using var storage = new DownloadPersistenceService(Path.Combine(directory.FullName, "downloads.json"));
                storage.SaveDownloads(model.Packages, sync: true);
                model.Packages.Clear();
                foreach (var package in storage.LoadDownloads()) model.Packages.Add(package);
                Assert.Equal(expectedRows, Rows());
                foreach (var item in new[] { hidden.Items[0], kept.Items[0] })
                    Assert.Equal(new byte[] { 5, 6, 7 }, File.ReadAllBytes(item.SaveFilePath + ".part"));
                if (File.Exists(parentFile.SaveFilePath))
                    Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(parentFile.SaveFilePath));
                if (File.Exists(childFile.SaveFilePath))
                    Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(childFile.SaveFilePath));
            }
            finally
            {
                view.Packages = null;
                model.RootPackages.CollectionChanged -= TrackRoots;
                model.SortColumn = null;
                model.SortDirection = null;
                model.ClearSearchFilter();
                model.Packages.Clear();
                model.SelectedStatusFilter = filter;
                foreach (var package in previous) model.Packages.Add(package);
                directory.Delete(true);
            }

            Guid[] Rows()
            {
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                return view.Items.Cast<DownloadListRow>().Select(row =>
                    row.Model is DownloadItem item ? item.Id : row.Package.Id).ToArray();
            }

            DownloadPackage Add(string name, string file, bool completed)
            {
                var package = new DownloadPackage { Name = name, SaveDirectory = directory.FullName, AutoPar2Repair = false,
                    HasCompletedNotified = completed };
                string path = Path.Combine(directory.FullName, file);
                File.WriteAllBytes(completed ? path : path + ".part", completed ? [1, 2, 3] : [5, 6, 7]);
                package.Items.Add(new DownloadItem { PackageId = package.Id, FileName = file, SaveFilePath = path,
                    Status = completed ? DownloadStatus.Completed : DownloadStatus.Paused,
                    DownloadedBytes = 3, TotalBytes = completed ? 3 : 10 });
                model.Packages.Add(package);
                return package;
            }
        });
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(10000)]
    public void Projection_LargePackageMovesBoundNotificationsAndRetainRows(int filesPerPackage)
    {
        RunInSta(() =>
        {
            var first = CreateProjectionPackage(filesPerPackage);
            var second = CreateProjectionPackage(filesPerPackage);
            var packages = new ObservableCollection<DownloadPackage> { first, second };
            var view = new DownloadListView { Packages = packages };
            try
            {
                var originalRows = view.Items.Cast<DownloadListRow>().ToDictionary(row => row.Model);
                int notifications = 0;
                ((INotifyCollectionChanged)view.ItemsSource).CollectionChanged += (_, _) => notifications++;
                var clock = Stopwatch.StartNew();
                packages.Move(1, 0);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                clock.Stop();
                _projectionOutput.WriteLine($"Projection only: {filesPerPackage} files per package; {notifications} notifications; {clock.Elapsed.TotalMilliseconds:F2} ms.");
                var expected = packages.SelectMany(package => new object[] { package }.Concat(package.Items));
                Assert.Equal(expected, view.Items.Cast<DownloadListRow>().Select(row => row.Model));
                int index = 0;
                foreach (DownloadListRow row in view.Items)
                {
                    Assert.Same(originalRows[row.Model], row);
                    Assert.Equal(index++, row.Index);
                }
                Assert.True(first.Items[0].IsSelected);
                Assert.True(second.Items[^1].IsSelected);
                Assert.InRange(notifications, 1, 1);
            }
            finally { view.Packages = null; }
        });
    }

    [Fact]
    public void Projection_LargeRenderedMovePreservesOffsetSelectionAndVirtualization()
    {
        RunInSta(() =>
        {
            var first = CreateProjectionPackage(1000);
            var second = CreateProjectionPackage(1000);
            var packages = new ObservableCollection<DownloadPackage> { first, second };
            var (viewer, list) = CreateList(packages, useFullTemplates: true);
            using var source = new HwndSource(new HwndSourceParameters("ProjectionViewportProbe")
            {
                Width = 600, Height = 280, PositionX = -32000, PositionY = -32000,
                WindowStyle = unchecked((int)0x80000000)
            });
            try
            {
                source.RootVisual = list;
                Layout(list);
                viewer.ScrollToVerticalOffset(1400);
                Layout(list);
                double offset = viewer.VerticalOffset;
                Assert.True(offset > 0);
                var clock = Stopwatch.StartNew();
                packages.Move(1, 0);
                Layout(list);
                clock.Stop();
                _projectionOutput.WriteLine($"Rendered move: 1000 files per package; projection and layout: {clock.Elapsed.TotalMilliseconds:F2} ms.");
                Assert.Equal(offset, viewer.VerticalOffset, 3);
                Assert.Same(second, Assert.IsType<DownloadListRow>(list.Items[0]).Model);
                var visible = Enumerable.Range(0, list.Items.Count)
                    .Select(index => list.ItemContainerGenerator.ContainerFromIndex(index)).Where(container => container != null).ToArray();
                Assert.InRange(visible.Length, 1, 80);
                bool selectedVisible = false;
                bool unselectedVisible = false;
                foreach (var container in visible)
                {
                    var presenter = FindVisual<ContentPresenter>(container)!;
                    if (presenter.Content is not DownloadItem item) continue;
                    var template = ((DownloadRowTemplateSelector)presenter.ContentTemplateSelector).ItemTemplate!;
                    var selection = Assert.IsType<Grid>(template.FindName("ItemSelectionBorder", presenter));
                    Assert.Equal(item.IsSelected ? 1 : 0, selection.Opacity);
                    selectedVisible |= item.IsSelected;
                    unselectedVisible |= !item.IsSelected;
                }
                Assert.True(selectedVisible);
                Assert.True(unselectedVisible);
                Assert.True(first.Items[0].IsSelected);
                Assert.True(second.Items[^1].IsSelected);
            }
            finally
            {
                source.RootVisual = null;
                ((DownloadListView)list).Packages = null;
            }
        });
    }

    [Fact]
    public void Projection_StatusFilterRemovalKeepsRetainedRowsSelectionAndScrollOffset()
    {
        RunInSta(() =>
        {
            bool previousTestMode = DownloadPersistenceService.IsTestEnvironment;
            DownloadPersistenceService.IsTestEnvironment = true;
            var model = new MainViewModel();
            var previousPackages = model.Packages.ToArray();
            var previousFilter = model.SelectedStatusFilter;
            try
            {
                model.Packages.Clear();
                var retained = CreateProjectionPackage(100);
                var leaving = new DownloadPackage { Status = DownloadStatus.Paused };
                model.Packages.Add(retained);
                model.Packages.Add(leaving);
                model.SelectedStatusFilter = DownloadStatusFilter.Paused;

                var (viewer, list) = CreateList(model.RootPackages, useFullTemplates: true);
                using var source = new HwndSource(new HwndSourceParameters("StatusFilterViewportProbe")
                {
                    Width = 600, Height = 280, PositionX = -32000, PositionY = -32000,
                    WindowStyle = unchecked((int)0x80000000)
                });
                try
                {
                    source.RootVisual = list;
                    Layout(list);
                    viewer.ScrollToVerticalOffset(300);
                    Layout(list);
                    double offset = viewer.VerticalOffset;
                    Assert.True(offset > 0);
                    var retainedRow = Assert.IsType<DownloadListRow>(list.Items[1]);
                    var retainedFile = Assert.IsType<DownloadItem>(retainedRow.Model);
                    Assert.True(retainedFile.IsSelected);
                    Assert.Same(leaving, Assert.IsType<DownloadListRow>(list.Items[^1]).Model);

                    leaving.Status = DownloadStatus.Completed;
                    model.RecalculateGlobalStats();
                    Layout(list);

                    Assert.DoesNotContain(list.Items.Cast<DownloadListRow>(), row => ReferenceEquals(row.Model, leaving));
                    Assert.Same(retainedRow, list.Items[1]);
                    Assert.True(retainedFile.IsSelected);
                    Assert.Equal(offset, viewer.VerticalOffset, 3);

                    model.ToggleColumnSort("Name");
                    model.SelectedStatusFilter = DownloadStatusFilter.All;
                    Layout(list);
                    Assert.Same(leaving, Assert.IsType<DownloadListRow>(list.Items[^1]).Model);
                    model.SearchFilterText = retainedFile.FileName;
                    Layout(list);
                    Assert.Same(retained, Assert.Single(model.RootPackages));
                    Assert.Same(retainedRow, list.Items[1]);
                    model.ClearSearchFilter();
                    Layout(list);
                    Assert.Same(retainedRow, list.Items[1]);
                    Assert.True(retainedFile.IsSelected);
                    Assert.Same(leaving, Assert.IsType<DownloadListRow>(list.Items[^1]).Model);
                }
                finally
                {
                    source.RootVisual = null;
                    ((DownloadListView)list).Packages = null;
                    model.ClearSearchFilter();
                    model.ClearColumnSort();
                }
            }
            finally
            {
                model.Packages.Clear();
                model.SelectedStatusFilter = previousFilter;
                foreach (var package in previousPackages) model.Packages.Add(package);
                DownloadPersistenceService.IsTestEnvironment = previousTestMode;
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Projection_SingleFileMovesAcrossLargeListsRemainIncremental(bool reverse)
    {
        RunInSta(() =>
        {
            var package = CreateProjectionPackage(2000);
            var view = new DownloadListView { Packages = new[] { package } };
            try
            {
                var source = view.ItemsSource;
                var originalRows = view.Items.Cast<DownloadListRow>().ToDictionary(row => row.Model);
                var actions = new List<NotifyCollectionChangedAction>();
                ((INotifyCollectionChanged)source).CollectionChanged += (_, args) => actions.Add(args.Action);
                package.Items[0].IsEditing = true;
                var editing = package.Items[0];
                package.Items.Move(reverse ? 1999 : 0, reverse ? 0 : 1999);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(NotifyCollectionChangedAction.Move, Assert.Single(actions));
                Assert.Same(source, view.ItemsSource);
                Assert.Equal(package.Items, view.Items.Cast<DownloadListRow>().Skip(1).Select(row => row.Model));
                foreach (DownloadListRow row in view.Items) Assert.Same(originalRows[row.Model], row);
                Assert.True(editing.IsEditing);
                actions.Clear();
                package.Items.Move(0, 0);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Empty(actions);
            }
            finally { view.Packages = null; }
        });
    }

    [Theory]
    [InlineData(8)]
    [InlineData(100)]
    public void Projection_MixedEditsSortsAndTransfersPreserveOrderOwnersAndRowIdentity(int files)
    {
        RunInSta(() =>
        {
            var packages = new ObservableCollection<DownloadPackage>(Enumerable.Range(0, 3).Select(_ => CreateProjectionPackage(files)));
            var view = new DownloadListView { Packages = packages };
            var knownRows = new Dictionary<object, DownloadListRow>();
            var random = new Random(7123);
            try
            {
                for (int step = 0; step < 120; step++)
                {
                    var package = packages[random.Next(packages.Count)];
                    switch (random.Next(8))
                    {
                        case 0: packages.Move(random.Next(3), random.Next(3)); break;
                        case 1: package.Items.Insert(random.Next(package.Items.Count + 1), new DownloadItem { Status = DownloadStatus.Paused }); break;
                        case 2 when package.Items.Count > 0: package.Items.RemoveAt(random.Next(package.Items.Count)); break;
                        case 3 when package.Items.Count > 0: package.Items.Move(random.Next(package.Items.Count), random.Next(package.Items.Count)); break;
                        case 4: package.IsExpanded = !package.IsExpanded; break;
                        case 5 when package.Items.Count > 0: package.Items[random.Next(package.Items.Count)] = new DownloadItem { Status = DownloadStatus.Paused }; break;
                        case 6 when package.Items.Count > 0:
                            var item = package.Items[0];
                            package.Items.RemoveAt(0);
                            packages[(packages.IndexOf(package) + 1) % packages.Count].Items.Add(item);
                            break;
                        case 7:
                            var sorted = MainViewModel.SortItems(package.Items.ToList(), "Name", ListSortDirection.Descending);
                            package.Items.Clear();
                            package.AddItems(sorted);
                            break;
                    }
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var models = packages.SelectMany(owner => new object[] { owner }.Concat(owner.Items)).ToHashSet();
                    foreach (var model in knownRows.Keys.Where(model => !models.Contains(model)).ToArray()) knownRows.Remove(model);
                    var expected = packages.SelectMany(owner => new object[] { owner }.Concat(owner.IsExpanded ? owner.Items : Enumerable.Empty<DownloadItem>())).ToArray();
                    Assert.Equal(expected, view.Items.Cast<DownloadListRow>().Select(row => row.Model));
                    int index = 0;
                    foreach (DownloadListRow row in view.Items)
                    {
                        Assert.Equal(index++, row.Index);
                        if (knownRows.TryGetValue(row.Model, out var previous)) Assert.Same(previous, row);
                        knownRows[row.Model] = row;
                        var owner = row.Model is DownloadPackage own ? own : packages.Single(candidate => candidate.Items.Contains((DownloadItem)row.Model));
                        Assert.Same(owner, row.Package);
                    }
                }
            }
            finally { view.Packages = null; }
        });
    }

    [Fact]
    public void Projection_LargeCollapseAndExpansionRetainAttachedRowsAndDropBoundaries()
    {
        RunInSta(() =>
        {
            var root = CreateProjectionPackage(200);
            var child = CreateProjectionPackage(200);
            child.ParentPackageId = root.Id;
            root.ClippedPackages.Add(child);
            root.IsDropAfter = true;
            var view = new DownloadListView { Packages = new[] { root } };
            try
            {
                var original = view.Items.Cast<DownloadListRow>().ToDictionary(row => row.Model);
                root.IsExpanded = false;
                child.IsExpanded = false;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(new object[] { root, child }, view.Items.Cast<DownloadListRow>().Select(row => row.Model));
                Assert.True(Assert.IsType<DownloadListRow>(view.Items[1]).HasPackageDropAfter);
                Assert.Equal(-1, original[root.Items[0]].Index);
                root.IsExpanded = true;
                child.IsExpanded = true;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(402, view.Items.Count);
                foreach (DownloadListRow row in view.Items) Assert.Same(original[row.Model], row);
                Assert.True(Assert.IsType<DownloadListRow>(view.Items[^1]).HasPackageDropAfter);
                Assert.True(Assert.IsType<DownloadListRow>(view.Items[^1]).IsClippedFile);
            }
            finally { view.Packages = null; }
        });
    }

    [Fact]
    public void FileBranches_StayAlignedAndEndAtTheLastFileAfterReorderAndRecycling()
    {
        RunInSta(() =>
        {
            var package = CreateProjectionPackage(3);
            var child = CreateProjectionPackage(2);
            child.ParentPackageId = package.Id;
            package.ClippedPackages.Add(child);
            var (viewer, list) = CreateList(new ObservableCollection<DownloadPackage> { package }, useFullTemplates: true);
            using var source = new HwndSource(new HwndSourceParameters("FileBranchViewportProbe")
            {
                Width = 600, Height = 280, PositionX = -32000, PositionY = -32000,
                WindowStyle = unchecked((int)0x80000000)
            });
            try
            {
                source.RootVisual = list;
                Layout(list);
                void CheckVisibleRows()
                {
                    int checkedFiles = 0;
                    foreach (var row in list.Items.Cast<DownloadListRow>())
                    {
                        var container = list.ItemContainerGenerator.ContainerFromIndex(row.Index);
                        if (container == null) continue;
                        var presenter = FindVisual<ContentPresenter>(container)!;
                        var selector = (DownloadRowTemplateSelector)presenter.ContentTemplateSelector;
                        var template = row.IsFile ? selector.ItemTemplate! : selector.PackageTemplate!;
                        var border = Assert.IsType<Border>(template.FindName(row.IsFile ? "ItemBorder" : "PackageBorder", presenter));
                        Assert.Equal(new CornerRadius(0), border.CornerRadius);
                        var selection = Assert.IsType<Grid>(template.FindName(row.IsFile ? "ItemSelectionBorder" : "PackageSelectionBorder", presenter));
                        Assert.All(selection.Children.OfType<Border>(), edge => Assert.Equal(new CornerRadius(0), edge.CornerRadius));
                        if (row.Model is not DownloadItem item) continue;
                        var connector = Assert.IsType<Grid>(template.FindName("ItemTreeConnector", presenter));
                        var continuation = Assert.IsType<Border>(template.FindName("ItemTreeContinuation", presenter));
                        var branch = Assert.IsType<Border>(template.FindName("ItemTreeBranch", presenter));
                        var icon = Assert.IsType<Image>(template.FindName("ItemFileIcon", presenter));
                        Assert.Equal(ReferenceEquals(row.Package.Items[^1], item) ? Visibility.Hidden : Visibility.Visible,
                            continuation.Visibility);
                        var branchCenter = branch.TranslatePoint(new Point(0, branch.ActualHeight / 2), border);
                        var iconCenter = icon.TranslatePoint(new Point(0, icon.ActualHeight / 2), border);
                        Assert.InRange(Math.Abs(branchCenter.Y - iconCenter.Y), 0, 1);
                        Assert.True(connector.TranslatePoint(new Point(connector.ActualWidth, 0), border).X < iconCenter.X);
                        checkedFiles++;
                    }
                    Assert.True(checkedFiles > 0);
                }
                CheckVisibleRows();
                package.Items.Move(2, 0);
                Layout(list);
                CheckVisibleRows();
                package.Items.RemoveAt(2);
                Layout(list);
                CheckVisibleRows();
                package.AddItems(Enumerable.Range(0, 80).Select(index => new DownloadItem { FileName = $"file-{index}.bin" }));
                Layout(list);
                viewer.ScrollToEnd();
                Layout(list);
                CheckVisibleRows();
                viewer.ScrollToTop();
                Layout(list);
                CheckVisibleRows();
                package.IsExpanded = false;
                Layout(list);
                CheckVisibleRows();
                package.IsExpanded = true;
                Layout(list);
                CheckVisibleRows();
            }
            finally
            {
                source.RootVisual = null;
                ((DownloadListView)list).Packages = null;
            }
        });
    }

    private static DownloadPackage CreateProjectionPackage(int files)
    {
        var package = new DownloadPackage { IsExpanded = true, AutoPar2Repair = false };
        package.AddItems(Enumerable.Range(0, files).Select(index => new DownloadItem
        {
            FileName = $"part-{index:D5}.bin", Status = DownloadStatus.Paused,
            IsSelected = index % 17 == 0 || index == files - 1
        }));
        return package;
    }
}
