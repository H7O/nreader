using System.Windows;

namespace NReader.Tests;

public class RowSelectionTests
{
    private static NotificationEntry Message(string title) =>
        new() { AppId = "app.one", AppName = "One", Time = DateTimeOffset.Now, Title = title };

    private static EntryRow Row(NotificationEntry entry) => new(entry, new AppVisual(entry.AppId, entry.AppName));

    [Fact]
    public void After_a_delete_it_moves_to_the_message_below_even_if_something_new_arrived_meanwhile()
    {
        NotificationEntry a = Message("A"), b = Message("B"), c = Message("C"), d = Message("D"), arrived = Message("N");
        var rowsBefore = new List<object> { new DateHeaderRow("Today"), Row(a), Row(b), Row(c), Row(d) };

        // C (position 3) was deleted. N arrived while the list was scrolled down, so the rows on
        // screen do not show it yet, and in the rebuilt list every position has shifted by one.
        var stillSaved = new HashSet<NotificationEntry> { arrived, a, b, d };

        Assert.Same(d, RowSelection.Neighbour(rowsBefore, 3, stillSaved));
    }

    [Fact]
    public void After_deleting_the_last_message_it_moves_to_the_one_above()
    {
        NotificationEntry a = Message("A"), b = Message("B");
        var rowsBefore = new List<object> { new DateHeaderRow("Today"), Row(a), Row(b) };

        Assert.Same(a, RowSelection.Neighbour(rowsBefore, 2, new HashSet<NotificationEntry> { a }));
    }

    [Fact]
    public void It_steps_over_day_headings_and_other_deleted_messages()
    {
        NotificationEntry a = Message("A"), b = Message("B"), c = Message("C");
        var rowsBefore = new List<object> { new DateHeaderRow("Today"), Row(a), Row(b), new DateHeaderRow("Yesterday"), Row(c) };

        // "Delete all from this app" took A and B together.
        Assert.Same(c, RowSelection.Neighbour(rowsBefore, 1, new HashSet<NotificationEntry> { c }));
    }

    [Fact]
    public void With_nothing_left_there_is_nothing_to_select()
    {
        var a = Message("A");
        var rowsBefore = new List<object> { new DateHeaderRow("Today"), Row(a) };

        Assert.Null(RowSelection.Neighbour(rowsBefore, 1, new HashSet<NotificationEntry>()));
        Assert.Null(RowSelection.Neighbour(null, 0, new HashSet<NotificationEntry>()));
        Assert.Null(RowSelection.Neighbour(rowsBefore, 5, new HashSet<NotificationEntry> { a }));
    }

    [Fact]
    public void A_screen_reader_is_given_the_message_itself()
    {
        var entry = new NotificationEntry { AppId = "app.one", AppName = "One", Time = DateTimeOffset.Now, Title = "Layla", Body = "line one\nline two", IsNew = true };

        string spoken = Row(entry).ToString();

        Assert.StartsWith("New, One, Layla, line one line two, ", spoken);
        Assert.Equal("Today", new DateHeaderRow("Today").ToString());
    }
}

public class TextDirectionTests
{
    [Theory]
    [InlineData("مرحبا، كيف حالك؟", FlowDirection.RightToLeft)]
    [InlineData("שלום", FlowDirection.RightToLeft)]
    [InlineData("123 مرحبا", FlowDirection.RightToLeft)]          // digits and punctuation do not decide
    [InlineData("🎉 مرحبا", FlowDirection.RightToLeft)]           // nor does an emoji in front
    [InlineData("Ali: مرحبا", FlowDirection.LeftToRight)]         // the first real letter does
    [InlineData("Hello", FlowDirection.LeftToRight)]
    [InlineData("", FlowDirection.LeftToRight)]
    [InlineData("482 913", FlowDirection.LeftToRight)]
    public void Text_is_laid_out_by_its_first_letter(string text, FlowDirection expected)
    {
        Assert.Equal(expected, TextDirection.Of(text));
    }
}
