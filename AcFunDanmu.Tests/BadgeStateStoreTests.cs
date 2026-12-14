using AcFunDanmu;
using Xunit;

namespace AcFunDanmu.Tests;

public class BadgeStateStoreTests
{
    [Fact]
    public void RoundTripsMarks()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "badge-state-tests", $"badges-{Guid.NewGuid():N}.json");
        var store = new BadgeStateStore(path);

        try
        {
            var marks = new Dictionary<NotifyCategory, BadgeWatermark>
            {
                [NotifyCategory.Like] = new(21, 900, 1700),
                [NotifyCategory.At] = new(3, 901, 1800),
            };

            Assert.True(store.Save(marks));

            var loaded = store.Load();

            Assert.Equal(2, loaded.Count);
            Assert.Equal(new BadgeWatermark(21, 900, 1700), loaded[NotifyCategory.Like]);
            Assert.Equal(new BadgeWatermark(3, 901, 1800), loaded[NotifyCategory.At]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingFileLoadsEmpty()
    {
        var store = new BadgeStateStore(Path.Combine(AppContext.BaseDirectory, "badge-state-tests", $"badges-{Guid.NewGuid():N}.json"));

        Assert.Empty(store.Load());
    }

    [Fact]
      public void CorruptFileLoadsEmpty()
      {
          var path = Path.Combine(AppContext.BaseDirectory, "badge-state-tests", $"badges-{Guid.NewGuid():N}.json");
          Directory.CreateDirectory(Path.GetDirectoryName(path)!);
          File.WriteAllText(path, "{not json");

        try
        {
            Assert.Empty(new BadgeStateStore(path).Load());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
