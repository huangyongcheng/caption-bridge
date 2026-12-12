using CaptionBridge.Core.Captions;
using CaptionBridge.Core.Uia;

namespace CaptionBridge.Core.Tests;

public class CaptionExtractorTests
{
    /// <summary>Tiny builder for fake UIA trees.</summary>
    private sealed class B(string controlType, string name = "", string id = "", string cls = "", params B[] children)
    {
        public UiaNode Build(UiaNode? parent = null, int depth = 0, string path = ".")
        {
            var node = new UiaNode
            {
                Depth = depth, Path = path, Parent = parent, ControlType = controlType,
                Name = name, AutomationId = id, ClassName = cls, RuntimeKey = $"rt:{path}",
            };
            for (var i = 0; i < children.Length; i++)
                node.Children.Add(children[i].Build(node, depth + 1, path == "." ? $"{i}" : $"{path}/{i}"));
            return node;
        }
    }

    private static B CaptionItem(string? speaker, string text) => speaker == null
        ? new B("ListItem", children: new B("Text", text))
        : new B("ListItem", children: [new B("Image", "avatar"), new B("Text", speaker), new B("Text", text)]);

    private static UiaNode TeamsWindow(params B[] items) =>
        new B("Window", "Meeting | Microsoft Teams", children:
            new B("Pane", children:
            [
                new B("Group", "Chat"),
                new B("List", "Live Captions", children: items),
            ])).Build();

    [Fact]
    public void Default_selectors_find_container_by_name()
    {
        var root = TeamsWindow(CaptionItem("Alice", "Hello"));
        var container = CaptionExtractor.FindContainer(root, new CaptionSelectors());
        Assert.NotNull(container);
        Assert.Equal("Live Captions", container!.Name);
    }

    [Fact]
    public void Returns_null_when_captions_are_off()
    {
        var root = new B("Window", "Teams", children: new B("Pane", "Chat")).Build();
        Assert.Null(CaptionExtractor.FindContainer(root, new CaptionSelectors()));
    }

    [Fact]
    public void Heuristic_takes_first_text_as_speaker_and_last_as_caption()
    {
        var root = TeamsWindow(CaptionItem("Alice", "Hello everyone"), CaptionItem("Bob", "Hi Alice"));
        var s = new CaptionSelectors();
        var items = CaptionExtractor.ExtractItems(CaptionExtractor.FindContainer(root, s)!, s);

        Assert.Equal(2, items.Count);
        Assert.Equal(("Alice", "Hello everyone"), (items[0].Speaker, items[0].Text));
        Assert.Equal(("Bob", "Hi Alice"), (items[1].Speaker, items[1].Text));
        Assert.NotEqual(items[0].Key, items[1].Key);
    }

    [Fact]
    public void Item_without_speaker_inherits_previous_speaker()
    {
        var root = TeamsWindow(CaptionItem("Alice", "First"), CaptionItem(null, "Second"));
        var s = new CaptionSelectors();
        var items = CaptionExtractor.ExtractItems(CaptionExtractor.FindContainer(root, s)!, s);
        Assert.Equal("Alice", items[1].Speaker);
        Assert.Equal("Second", items[1].Text);
    }

    [Fact]
    public void Explicit_selectors_from_config_are_used()
    {
        var root = new B("Window", children:
            new B("Group", id: "captionsPane", children:
            [
                new B("Group", cls: "caption-item", children:
                [
                    new B("Text", "Carol", cls: "author"),
                    new B("Text", "Ship it", cls: "caption-text"),
                    new B("Text", "10:02"),
                ]),
                new B("Button", "Settings"),
            ])).Build();

        var s = new CaptionSelectors
        {
            Container = [new NodeSelector { AutomationId = "captionsPane" }],
            Item = new NodeSelector { Scope = SearchScope.Children, ClassNameRegex = "caption-item" },
            Speaker = new NodeSelector { ClassNameRegex = "^author$" },
            Text = new NodeSelector { ClassNameRegex = "caption-text" },
        };

        var container = CaptionExtractor.FindContainer(root, s);
        var items = CaptionExtractor.ExtractItems(container!, s);
        var item = Assert.Single(items);
        Assert.Equal(("Carol", "Ship it"), (item.Speaker, item.Text));
    }

    [Fact]
    public void Multi_step_container_path()
    {
        var root = TeamsWindow(CaptionItem("Alice", "Hi"));
        var s = new CaptionSelectors
        {
            Container =
            [
                new NodeSelector { ControlType = "Pane" },
                new NodeSelector { Scope = SearchScope.Children, ControlType = "List" },
            ],
        };
        Assert.Equal("Live Captions", CaptionExtractor.FindContainer(root, s)?.Name);
    }

    [Fact]
    public void Empty_items_are_skipped()
    {
        var root = TeamsWindow(new B("ListItem"), CaptionItem("Alice", "Hi"));
        var s = new CaptionSelectors();
        var items = CaptionExtractor.ExtractItems(CaptionExtractor.FindContainer(root, s)!, s);
        Assert.Single(items);
    }
}
