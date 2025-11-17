using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using AutoMapper;
using FluentValidation;
using Pomelo.EntityFrameworkCore.MySql; // Pomelo MySQL provider

var builder = WebApplication.CreateBuilder(args);
var isDev = builder.Environment.IsDevelopment();
var useInMemory = builder.Configuration.GetValue<bool>("UseInMemory"); // set in appsettings or env (default false)

builder.Services.AddDbContext<AppDbContext>(opt =>
{
    // In-Memory for dev/testing, MySQL for production
    if (useInMemory)
    {
        opt.UseInMemoryDatabase("closet-dev");
    }
    else
    {
        // Prefer connection string from appsettings.json
        var cs = builder.Configuration.GetConnectionString("Default")
                 ?? throw new Exception("Database connection string is not configured in 'Default' connection string");
        opt.UseMySql(cs, ServerVersion.AutoDetect(cs));
    }
});

builder.Services.AddAutoMapper(typeof(MappingProfile));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddValidatorsFromAssemblyContaining<CreateItemDtoValidator>();
// Explicit DI registrations so Swagger endpoints can resolve validators
builder.Services.AddScoped<FluentValidation.IValidator<CreateItemDto>, CreateItemDtoValidator>();
builder.Services.AddScoped<FluentValidation.IValidator<CreateOutfitDto>, CreateOutfitDtoValidator>();

var app = builder.Build();

// Ensure DB only

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (useInMemory)
    {
        db.Database.EnsureCreated(); // ephemeral, no seed
    }
    else
    {
        db.Database.Migrate();       // persistent file DB
    }
}

app.UseSwagger();
app.UseSwaggerUI();

// Clothing Set Up

// Get
app.MapGet("/items", async ([AsParameters] ItemQuery query, AppDbContext db, IMapper mapper) =>
{
    IQueryable<ClothingItem> q = db.ClothingItems
        .Include(i => i.ItemTags).ThenInclude(t => t.Tag);

    if (!string.IsNullOrWhiteSpace(query.Search))
        q = q.Where(i => i.Name.Contains(query.Search));
    if (query.Category is not null)
        q = q.Where(i => i.Category == query.Category);
    if (query.Season is not null)
        q = q.Where(i => i.Season == query.Season);
    if (query.Color is not null)
        q = q.Where(i => i.Color == query.Color);
    if (query.Tags is { Length: > 0 })
        q = q.Where(i => i.ItemTags.Any(t => query.Tags!.Contains(t.Tag.Name)));

    var items = await q.OrderByDescending(i => i.CreatedUtc).ToListAsync();
    return Results.Ok(items.Select(mapper.Map<ItemDto>));
});

app.MapGet("/items/{id:int}", async (int id, AppDbContext db, IMapper mapper) =>
{
    var item = await db.ClothingItems.Include(i => i.ItemTags).ThenInclude(t => t.Tag).FirstOrDefaultAsync(i => i.Id == id);
    return item is null ? Results.NotFound() : Results.Ok(mapper.Map<ItemDto>(item));
});

// New Item
app.MapPost("/items", async ([FromBody] CreateItemDto dto, AppDbContext db, IValidator<CreateItemDto> validator, IMapper mapper) =>
{
    var v = await validator.ValidateAsync(dto);
    if (!v.IsValid) return Results.ValidationProblem(v.ToDictionary());

    var entity = mapper.Map<ClothingItem>(dto);

    if (dto.Tags is not null)
    {
        foreach (var name in dto.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct())
        {
            var tag = await db.Tags.FirstOrDefaultAsync(t => t.Name == name) ?? new Tag { Name = name };
            entity.ItemTags.Add(new ItemTag { Item = entity, Tag = tag });
        }
    }

    db.ClothingItems.Add(entity);
    await db.SaveChangesAsync();

    return Results.Created($"/items/{entity.Id}", mapper.Map<ItemDto>(entity));
});

//Edit Item
app.MapPut("/items/{id:int}", async (int id, [FromBody] UpdateItemDto dto, AppDbContext db, IValidator<CreateItemDto> validator) =>
{
    var val = await validator.ValidateAsync(dto);
    if (!val.IsValid) return Results.ValidationProblem(val.ToDictionary());

    var item = await db.ClothingItems.Include(i => i.ItemTags).ThenInclude(t => t.Tag).FirstOrDefaultAsync(i => i.Id == id);
    if (item is null) return Results.NotFound();

    item.Name = dto.Name;
    item.Category = dto.Category;
    item.Season = dto.Season;
    item.Color = dto.Color;

    if (dto.Tags is not null)
    {
        item.ItemTags.Clear();
        foreach (var name in dto.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct())
        {
            var tag = await db.Tags.FirstOrDefaultAsync(t => t.Name == name) ?? new Tag { Name = name };
            item.ItemTags.Add(new ItemTag { ItemId = item.Id, Tag = tag });
        }
    }

    await db.SaveChangesAsync();
    return Results.NoContent();
});

// Delete Clothing
app.MapDelete("/items/{id:int}", async (int id, AppDbContext db) =>
{
    var item = await db.ClothingItems.FindAsync(id);
    if (item is null) return Results.NotFound();
    db.ClothingItems.Remove(item);
    await db.SaveChangesAsync();
    return Results.NoContent();
});

// Outfits Set Up

//Get
app.MapGet("/outfits", async (AppDbContext db, IMapper mapper) =>
{
    var outfits = await db.Outfits
        .Include(o => o.OutfitItems).ThenInclude(oi => oi.Item)
        .Include(o => o.OutfitTags).ThenInclude(ot => ot.Tag)
        .OrderByDescending(o => o.CreatedUtc)
        .ToListAsync();

    return Results.Ok(outfits.Select(mapper.Map<OutfitDto>));
});

app.MapGet("/outfits/{id:int}", async (int id, AppDbContext db, IMapper mapper) =>
{
    var outfit = await db.Outfits
        .Include(o => o.OutfitItems).ThenInclude(oi => oi.Item)
        .Include(o => o.OutfitTags).ThenInclude(ot => ot.Tag)
        .FirstOrDefaultAsync(o => o.Id == id);

    return outfit is null ? Results.NotFound() : Results.Ok(mapper.Map<OutfitDto>(outfit));
});

// New Outfit (Manual)
app.MapPost("/outfits", async ([FromBody] CreateOutfitDto dto, AppDbContext db, IMapper mapper, IValidator<CreateOutfitDto> validator) =>
{
    var v = await validator.ValidateAsync(dto);
    if (!v.IsValid) return Results.ValidationProblem(v.ToDictionary());

    var items = await db.ClothingItems.Where(i => dto.ItemIds.Contains(i.Id)).ToListAsync();
    if (items.Count != dto.ItemIds.Count) return Results.BadRequest(new { message = "One or more items not found" });

    var outfit = new Outfit { Name = dto.Name };
    outfit.OutfitItems = items.Select(i => new OutfitItem { Outfit = outfit, Item = i }).ToList();

    if (dto.Tags is not null)
    {
        foreach (var name in dto.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct())
        {
            var tag = await db.Tags.FirstOrDefaultAsync(t => t.Name == name) ?? new Tag { Name = name };
            outfit.OutfitTags.Add(new OutfitTag { Outfit = outfit, Tag = tag });
        }
    }

    db.Outfits.Add(outfit);
    await db.SaveChangesAsync();

    return Results.Created($"/outfits/{outfit.Id}", mapper.Map<OutfitDto>(outfit));
});

// New Outfit Suggestion
app.MapPost("/outfits/suggest", async ([FromBody] SuggestOutfitRequest req, AppDbContext db, IMapper mapper) =>
{
    // season filter that prefers exact season and falls back to All
    IQueryable<ClothingItem> Seasoned(IQueryable<ClothingItem> q, ItemCategory category)
    {
        q = q.Where(i => i.Category == category)
             .Include(i => i.ItemTags).ThenInclude(t => t.Tag);

        // Season handling:
        //  - null  => no preference (any season)
        //  - All   => prefer All-season items, but allow seasonal as fallback
        //  - Other => prefer exact season, then All
        if (req.Season is null)
            return q.OrderBy(i => i.Name);

        if (req.Season == ItemSeason.All)
            return q.OrderByDescending(i => i.Season == ItemSeason.All)
                    .ThenBy(i => i.Name);

        var s = req.Season.Value;
        return q.Where(i => i.Season == s || i.Season == ItemSeason.All)
                .OrderByDescending(i => i.Season == s)
                .ThenBy(i => i.Name);
    }

    // very light tag preference from words in the name
    var preferred = (req.Name ?? "")
        .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(t => t.ToLowerInvariant())
        .ToHashSet();

    bool HasPreferred(ClothingItem i) => i.ItemTags.Any(t => preferred.Contains(t.Tag.Name.ToLower()));

    // choose a Top (highest score by season + name-tag preference)
    var tops = await Seasoned(db.ClothingItems.AsQueryable(), ItemCategory.Top).ToListAsync();
    if (!tops.Any()) return Results.BadRequest(new { message = "No tops available to build a suggestion." });

    // preference: tokens from req.Name as tags on item
    int TagPrefScore(ClothingItem i)
        => i.ItemTags.Count == 0 ? 0 : i.ItemTags.Count(t => preferred.Contains(t.Tag.Name.ToLower()));

    int SeasonScore(ClothingItem i)
    {
        if (req.Season is null) return 0;
        if (req.Season == ItemSeason.All) return i.Season == ItemSeason.All ? 2 : 1; // prefer All but allow others
        return i.Season == req.Season ? 3 : (i.Season == ItemSeason.All ? 2 : 0);
    }

    ClothingItem? BestByScore(IEnumerable<ClothingItem> list, Func<ClothingItem, int> scorer)
        => list.OrderByDescending(scorer).ThenBy(i => i.Name).FirstOrDefault();

    var top = BestByScore(tops, i => SeasonScore(i) + TagPrefScore(i));
    if (top is null) return Results.BadRequest(new { message = "No tops available to build a suggestion." });

    // color compatibility fix it later
    ItemColor? Contrast(ItemColor? c) => c switch
    {
        ItemColor.White => ItemColor.Black,
        ItemColor.Black => ItemColor.White,
        ItemColor.Blue => ItemColor.Brown,
        ItemColor.Brown => ItemColor.Blue,
        ItemColor.Gray => ItemColor.Blue,
        ItemColor.Navy => ItemColor.White,
        _ => null
    };

    bool SameFamily(ItemColor? a, ItemColor? b)
        => a is null || b is null ? false : (a == b || (a == ItemColor.Blue && b == ItemColor.Navy) || (a == ItemColor.Navy && b == ItemColor.Blue) || (a == ItemColor.Gray && b == ItemColor.Black));

    int ColorCompatScore(ItemColor? a, ItemColor? b)
    {
        if (a is null || b is null) return 0;
        if (b == Contrast(a)) return 3;     // strong contrast
        if (SameFamily(a, b)) return 2;     // harmonious family
        return 1;                           // neutral/other
    }

    // pick Bottom maximizing season + tag + color compatibility with Top
    var bottoms = await Seasoned(db.ClothingItems.AsQueryable(), ItemCategory.Bottom).ToListAsync();
    var bottom = BestByScore(bottoms, b => SeasonScore(b) + TagPrefScore(b) + ColorCompatScore(top.Color, b.Color));
    if (bottom is null) return Results.BadRequest(new { message = "No bottoms available to build a suggestion." });

    // optional: Shoe (score vs Bottom), Accessory (score vs Top), Hat (score vs Top)
    var shoes = await Seasoned(db.ClothingItems.AsQueryable(), ItemCategory.Shoe).ToListAsync();
    var shoe = BestByScore(shoes, s => SeasonScore(s) + TagPrefScore(s) + ColorCompatScore(bottom.Color, s.Color));

    var accessories = await Seasoned(db.ClothingItems.AsQueryable(), ItemCategory.Accessory).ToListAsync();
    var accessory = BestByScore(accessories, a => SeasonScore(a) + TagPrefScore(a) + ColorCompatScore(top.Color, a.Color));

    var hats = await Seasoned(db.ClothingItems.AsQueryable(), ItemCategory.Hat).ToListAsync();
    var hat = BestByScore(hats, h => SeasonScore(h) + TagPrefScore(h) + ColorCompatScore(top.Color, h.Color));

    // build preview list (top, bottom, optional shoe/accessory/hat)
    var chosen = new List<ClothingItem> { top, bottom };
    if (shoe is not null) chosen.Add(shoe);
    if (accessory is not null) chosen.Add(accessory);
    if (hat is not null) chosen.Add(hat);

    if (!req.Save)
    {
        var preview = chosen.Select(mapper.Map<ItemDto>).ToList();
        return Results.Ok(new
        {
            name = req.Name ?? "Suggested Outfit",
            items = preview,
            rationale = $"Top='{top.Name}', Bottom='{bottom.Name}'"
                        + (shoe is not null ? $", Shoe='{shoe.Name}'" : "")
                        + (accessory is not null ? $", Accessory='{accessory.Name}'" : "")
                        + (hat is not null ? $", Hat='{hat.Name}'" : "")
                        + (req.Season is not null ? $" for season {req.Season}" : "")
                        + (preferred.Count > 0 ? $" preferring tags: {string.Join(", ", preferred)}" : "")
        });
    }

    // save as Outfit
    var outfit = new Outfit { Name = req.Name ?? "Suggested Outfit" };
    outfit.OutfitItems.Add(new OutfitItem { Outfit = outfit, ItemId = top.Id });
    outfit.OutfitItems.Add(new OutfitItem { Outfit = outfit, ItemId = bottom.Id });
    if (shoe is not null) outfit.OutfitItems.Add(new OutfitItem { Outfit = outfit, ItemId = shoe.Id });
    if (accessory is not null) outfit.OutfitItems.Add(new OutfitItem { Outfit = outfit, ItemId = accessory.Id });
    if (hat is not null) outfit.OutfitItems.Add(new OutfitItem { Outfit = outfit, ItemId = hat.Id });

    if (req.Tags is not null)
    {
        foreach (var tagName in req.Tags.Where(t => !string.IsNullOrWhiteSpace(t))
                                        .Select(t => t.Trim())
                                        .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var tag = await db.Tags.FirstOrDefaultAsync(t => t.Name == tagName)
                      ?? new Tag { Name = tagName };
            outfit.OutfitTags.Add(new OutfitTag { Outfit = outfit, Tag = tag });
        }
    }

    db.Outfits.Add(outfit);
    await db.SaveChangesAsync();

    var created = await db.Outfits
        .Include(o => o.OutfitItems).ThenInclude(oi => oi.Item)
        .Include(o => o.OutfitTags).ThenInclude(ot => ot.Tag)
        .FirstAsync(o => o.Id == outfit.Id);

    return Results.Created($"/outfits/{outfit.Id}", mapper.Map<OutfitDto>(created));
});

// Edit Outfit
app.MapPut("/outfits/{id:int}", async (int id, [FromBody] UpdateOutfitDto dto, AppDbContext db, IMapper mapper) =>
{
    var outfit = await db.Outfits
        .Include(o => o.OutfitItems)
        .Include(o => o.OutfitTags).ThenInclude(t => t.Tag)
        .FirstOrDefaultAsync(o => o.Id == id);

    if (outfit is null) return Results.NotFound();

    if (!string.IsNullOrWhiteSpace(dto.Name)) outfit.Name = dto.Name;

    if (dto.ItemIds is not null)
    {
        var items = await db.ClothingItems.Where(i => dto.ItemIds.Contains(i.Id)).ToListAsync();
        if (items.Count != dto.ItemIds.Count) return Results.BadRequest(new { message = "One or more items not found" });
        outfit.OutfitItems.Clear();
        foreach (var i in items)
            outfit.OutfitItems.Add(new OutfitItem { OutfitId = outfit.Id, ItemId = i.Id });
    }

    if (dto.Tags is not null)
    {
        outfit.OutfitTags.Clear();
        foreach (var name in dto.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct())
        {
            var tag = await db.Tags.FirstOrDefaultAsync(t => t.Name == name) ?? new Tag { Name = name };
            outfit.OutfitTags.Add(new OutfitTag { OutfitId = outfit.Id, Tag = tag });
        }
    }

    await db.SaveChangesAsync();
    return Results.NoContent();
});

// Delete Outfit
app.MapDelete("/outfits/{id:int}", async (int id, AppDbContext db) =>
{
    var outfit = await db.Outfits.Include(o => o.OutfitItems).Include(o => o.OutfitTags).FirstOrDefaultAsync(o => o.Id == id);
    if (outfit is null) return Results.NotFound();
    db.Outfits.Remove(outfit);
    await db.SaveChangesAsync();
    return Results.NoContent();
});


app.Run();


// All the Data Types Stuff


public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<ClothingItem> ClothingItems => Set<ClothingItem>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<ItemTag> ItemTags => Set<ItemTag>();
    public DbSet<Outfit> Outfits => Set<Outfit>();
    public DbSet<OutfitItem> OutfitItems => Set<OutfitItem>();
    public DbSet<OutfitTag> OutfitTags => Set<OutfitTag>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ItemTag>().HasKey(x => new { x.ItemId, x.TagId });
        b.Entity<ItemTag>()
            .HasOne(x => x.Item).WithMany(i => i.ItemTags).HasForeignKey(x => x.ItemId);
        b.Entity<ItemTag>()
            .HasOne(x => x.Tag).WithMany(t => t.ItemTags).HasForeignKey(x => x.TagId);

        b.Entity<OutfitItem>().HasKey(x => new { x.OutfitId, x.ItemId });
        b.Entity<OutfitItem>()
            .HasOne(x => x.Outfit).WithMany(o => o.OutfitItems).HasForeignKey(x => x.OutfitId);
        b.Entity<OutfitItem>()
            .HasOne(x => x.Item).WithMany().HasForeignKey(x => x.ItemId);

        b.Entity<OutfitTag>().HasKey(x => new { x.OutfitId, x.TagId });
        b.Entity<OutfitTag>()
            .HasOne(x => x.Outfit).WithMany(o => o.OutfitTags).HasForeignKey(x => x.OutfitId);
        b.Entity<OutfitTag>()
            .HasOne(x => x.Tag).WithMany(t => t.OutfitTags).HasForeignKey(x => x.TagId);

        b.Entity<Tag>().HasIndex(t => t.Name).IsUnique();
    }
}

public enum ItemCategory { Top = 1, Bottom = 2, Outerwear = 3, Shoe = 4, Accessory = 5, Hat = 6 }
public enum ItemSeason { All = 0, Spring = 1, Summer = 2, Fall = 3, Winter = 4 }
public enum ItemColor { White = 0, Black = 1, Blue = 2, Red = 3, Green = 4, Gray = 5, Brown = 6, Tan = 7, Navy = 8, Yellow = 9, Pink = 10, Purple = 11, Orange = 12 }

public class ClothingItem
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public ItemCategory Category { get; set; }
    public ItemSeason Season { get; set; } = ItemSeason.All;
    public ItemColor? Color { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public List<ItemTag> ItemTags { get; set; } = new();
}

public class Tag
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;

    public List<ItemTag> ItemTags { get; set; } = new();
    public List<OutfitTag> OutfitTags { get; set; } = new();
}

public class ItemTag
{
    public int ItemId { get; set; }
    public ClothingItem Item { get; set; } = null!;
    public int TagId { get; set; }
    public Tag Tag { get; set; } = null!;
}

public class Outfit
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public List<OutfitItem> OutfitItems { get; set; } = new();
    public List<OutfitTag> OutfitTags { get; set; } = new();
}

public class OutfitItem
{
    public int OutfitId { get; set; }
    public Outfit Outfit { get; set; } = null!;
    public int ItemId { get; set; }
    public ClothingItem Item { get; set; } = null!;
}

public class OutfitTag
{
    public int OutfitId { get; set; }
    public Outfit Outfit { get; set; } = null!;
    public int TagId { get; set; }
    public Tag Tag { get; set; } = null!;
}

public record ItemDto(
    int Id,
    string Name,
    ItemCategory Category,
    ItemSeason Season,
    ItemColor? Color,
    DateTime CreatedUtc,
    List<string> Tags
);

public class CreateItemDto
{
    public string Name { get; set; } = string.Empty;
    public ItemCategory Category { get; set; }
    public ItemSeason Season { get; set; } = ItemSeason.All;
    public ItemColor? Color { get; set; }
    public List<string>? Tags { get; set; }
}

public class UpdateItemDto : CreateItemDto { }

public class ItemQuery
{
    public string? Search { get; set; }
    public ItemCategory? Category { get; set; }
    public ItemSeason? Season { get; set; }
    public ItemColor? Color { get; set; }
    public string[]? Tags { get; set; }
}

public class OutfitDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public List<ItemDto> Items { get; set; } = new();
    public List<string> Tags { get; set; } = new();
}

public class CreateOutfitDto
{
    public string Name { get; set; } = string.Empty;
    public List<int> ItemIds { get; set; } = new();
    public List<string>? Tags { get; set; }
}

public class UpdateOutfitDto
{
    public string? Name { get; set; }
    public List<int>? ItemIds { get; set; }
    public List<string>? Tags { get; set; }
}

public class SuggestOutfitRequest
{
    public string? Name { get; set; }
    public ItemSeason? Season { get; set; }
    public bool Save { get; set; } = false;      // if true, persist suggestion
    public List<string>? Tags { get; set; }      // optional tags to attach when saving
}

public class MappingProfile : Profile
{
    public MappingProfile()
    {
        CreateMap<ClothingItem, ItemDto>()
            .ForCtorParam("Tags", opt => opt.MapFrom(src => src.ItemTags.Select(t => t.Tag.Name).ToList()));

        CreateMap<CreateItemDto, ClothingItem>();
        CreateMap<UpdateItemDto, ClothingItem>();

        CreateMap<Outfit, OutfitDto>()
            .ForMember(d => d.Items, opt => opt.MapFrom(src => src.OutfitItems.Select(oi => oi.Item)))
            .ForMember(d => d.Tags, opt => opt.MapFrom(src => src.OutfitTags.Select(ot => ot.Tag.Name).ToList()));
    }
}

public class CreateItemDtoValidator : AbstractValidator<CreateItemDto>
{
    public CreateItemDtoValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleForEach(x => x.Tags!).MaximumLength(30).When(x => x.Tags != null);
    }
}

public class CreateOutfitDtoValidator : AbstractValidator<CreateOutfitDto>
{
    public CreateOutfitDtoValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.ItemIds)
            .NotEmpty().WithMessage("At least one item is required.")
            .Must(ids => ids.All(id => id > 0)).WithMessage("All item ids must be positive.");
        RuleForEach(x => x.Tags!).MaximumLength(30).When(x => x.Tags != null);
    }
}

public static class ValidationExtensions
{
    public static IDictionary<string, string[]> ToDictionary(this FluentValidation.Results.ValidationResult result)
        => result.Errors
                 .GroupBy(e => e.PropertyName)
                 .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray());
}
