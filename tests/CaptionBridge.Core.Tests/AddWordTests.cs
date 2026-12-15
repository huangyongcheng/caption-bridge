using System.Text.Json;
using CaptionBridge.Core.Learning;
using Xunit;

namespace CaptionBridge.Core.Tests;

public class AddWordTests
{
    [Fact]
    public void ParseAutofill_reads_the_fields_and_cleans_them()
    {
        var reply = """
            Here you go:
            { "ipa": "/ˈdeɪli ˈstændʌp/", "pos": "Phrase", "vi": "buổi họp đứng hằng ngày",
              "example": "We keep the daily stand-up short.", "exampleVi": "Chúng tôi giữ buổi họp đứng ngắn gọn.",
              "memo": "stand-up = đứng lên" }
            """;

        var info = ClaudeSentenceTutor.ParseAutofill(reply);

        Assert.NotNull(info);
        Assert.Equal("ˈdeɪli ˈstændʌp", info!.Ipa);
        Assert.Equal("phrase", info.Pos);
        Assert.Equal("buổi họp đứng hằng ngày", info.Meaning);
        Assert.Equal("We keep the daily stand-up short.", info.Example);
        Assert.Equal("Chúng tôi giữ buổi họp đứng ngắn gọn.", info.ExampleVi);
        Assert.Equal("stand-up = đứng lên", info.Memo);
    }

    [Fact]
    public void ParseAutofill_missing_fields_are_empty_and_a_translation_needs_its_example()
    {
        var info = ClaudeSentenceTutor.ParseAutofill("""{ "vi": "hôm qua", "exampleVi": "mồ côi" }""");

        Assert.NotNull(info);
        Assert.Equal("hôm qua", info!.Meaning);
        Assert.Equal("", info.Ipa);
        Assert.Equal("", info.Example);
        Assert.Equal("", info.ExampleVi);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sorry, I can't")]
    [InlineData("{ not json }")]
    public void ParseAutofill_returns_null_for_anything_else(string reply)
    {
        Assert.Null(ClaudeSentenceTutor.ParseAutofill(reply));
    }

    [Fact]
    public void BuildVideoBody_has_the_fields_of_the_video_list_request()
    {
        var entry = new VocabularyEntry(" stand-up ", "ˈstændʌp", "noun", "họp đứng",
            "We have a stand-up at nine.", "Chúng tôi họp đứng lúc chín giờ.", "AI-Daily 2026-12-12");

        using var doc = JsonDocument.Parse(HanzilingoNotebook.BuildVideoBody(entry));
        var root = doc.RootElement;

        Assert.Equal("stand-up", root.GetProperty("word").GetString());
        Assert.Equal("ˈstændʌp", root.GetProperty("phonetic").GetString());
        Assert.Equal("họp đứng", root.GetProperty("meaning_vi").GetString());
        Assert.Equal("We have a stand-up at nine.", root.GetProperty("example").GetString());
        Assert.Equal("Chúng tôi họp đứng lúc chín giờ.", root.GetProperty("example_translation").GetString());
    }

    [Fact]
    public void BuildVideoBody_leaves_out_an_empty_example()
    {
        var entry = new VocabularyEntry("stand-up", "", "", "họp đứng", "", "", "");

        using var doc = JsonDocument.Parse(HanzilingoNotebook.BuildVideoBody(entry));

        Assert.False(doc.RootElement.TryGetProperty("example", out _));
        Assert.False(doc.RootElement.TryGetProperty("example_translation", out _));
    }

    [Fact]
    public void BuildBody_sends_the_note_as_the_memo()
    {
        var entry = new VocabularyEntry("stand-up", "", "", "họp đứng", "", "", "") { Note = " đứng lên " };

        using var doc = JsonDocument.Parse(HanzilingoNotebook.BuildBody(entry));
        using var notes = JsonDocument.Parse(doc.RootElement.GetProperty("notes").GetString()!);

        Assert.Equal("đứng lên", notes.RootElement.GetProperty("memo").GetString());
    }
}
