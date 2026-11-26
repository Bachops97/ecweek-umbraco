using System.Text.Json.Nodes;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Extensions;

namespace MyProject.Site;

/// <summary>Reads the "Site Settings" node (header, footer, texts) for the views.</summary>
public static class SiteSettings
{
    public static IPublishedContent? Node(this HttpContext http)
    {
        if (http.Items["ecweek-site"] is IPublishedContent cached) return cached;
        var node = http.RequestServices.GetRequiredService<IPublishedContentQuery>().ContentAtRoot().FirstOrDefault(c => c.ContentType.Alias == "siteSettings");
        if (node != null) http.Items["ecweek-site"] = node;
        return node;
    }

    /// <summary>Editable text: a line "key = value" in Site Settings -> Texts; falls back to the built-in wording.</summary>
    public static string T(this HttpContext http, string key, string fallback)
    {
        if (http.Items["ecweek-texts"] is not Dictionary<string, string> map)
        {
            map = new(StringComparer.OrdinalIgnoreCase);
            foreach (var line in (http.Node()?.Value<string>("uiText") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var i = line.IndexOf('=');
                if (i > 0) map[line[..i].Trim()] = line[(i + 1)..].Trim();
            }
            http.Items["ecweek-texts"] = map;
        }
        return map.TryGetValue(key, out var v) && v != "" ? v : fallback;
    }
}

public class SiteSettingsComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder) => builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, SiteSettingsSetup>();
}

/// <summary>On first start creates the Site Settings document types and the Site Settings node with today's menu, footer and texts.</summary>
public class SiteSettingsSetup(IContentTypeService types, IDataTypeService dataTypes, IContentService content, IShortStringHelper shortString,
    PropertyEditorCollection editors, IConfigurationEditorJsonSerializer json, ILogger<SiteSettingsSetup> log) : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    const string TextBox = "Umbraco.TextBox", TextArea = "Umbraco.TextArea", Media = "Umbraco.MediaPicker3", Block = "Umbraco.BlockList", Drop = "Umbraco.DropDown.Flexible";

    public async Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken ct)
    {
        try
        {
            if (types.Get("siteSettings") == null) await CreateTypes();
            if (!content.GetRootContent().Any(c => c.ContentType.Alias == "siteSettings")) CreateContent();
        }
        catch (Exception ex) { log.LogError(ex, "Site Settings setup failed"); }
    }

    async Task<IDataType> DataTypeByEditor(string editorAlias) =>
        (await dataTypes.GetByEditorAliasAsync(editorAlias)).First();

    async Task<IDataType> MakeDataType(string name, string editorAlias, string ui, Dictionary<string, object> config)
    {
        var existing = (await dataTypes.GetByEditorAliasAsync(editorAlias)).FirstOrDefault(d => d.Name == name);
        if (existing != null) return existing;
        var dt = new DataType(editors[editorAlias], json) { Name = name, EditorUiAlias = ui, ConfigurationData = config };
        var r = await dataTypes.CreateAsync(dt, Constants.Security.SuperUserKey);
        if (!r.Success) throw new InvalidOperationException("Data type " + name + ": " + r.Status);
        return r.Result;
    }

    IPropertyType Prop(IDataType dt, string alias, string name, string desc = "") => new PropertyType(shortString, dt, alias) { Name = name, Description = desc };

    async Task<IContentType> Make(string alias, string name, string icon, bool element, bool root, params (string group, IPropertyType prop)[] props)
    {
        var ct = new ContentType(shortString, -1) { Alias = alias, Name = name, Icon = icon, IsElement = element, AllowedAsRoot = root };
        foreach (var (g, p) in props) ct.AddPropertyType(p, g.ToLowerInvariant().Replace(' ', '-'), g);
        var r = await types.CreateAsync(ct, Constants.Security.SuperUserKey);
        if (!r.Success) throw new InvalidOperationException("Type " + alias + ": " + r.Result);
        return ct;
    }

    public static Dictionary<string, object> Blocks(Guid key, string label) =>
        new() { ["blocks"] = new List<Dictionary<string, object>> { new() { ["contentElementTypeKey"] = key, ["label"] = label, ["forceHideContentEditorInOverlay"] = false } } };

    async Task CreateTypes()
    {
        var text = await DataTypeByEditor(TextBox);
        var area = await DataTypeByEditor(TextArea);
        var image = await DataTypeByEditor(Media);

        var link = await Make("siteLink", "Link", "icon-link", true, false, ("Content", Prop(text, "label", "Label")), ("Content", Prop(text, "link", "Link", "A page address such as /events/ or a full address https://...")));
        var linkList = await MakeDataType("Link List", Block, "Umb.PropertyEditorUi.BlockList", Blocks(link.Key, "{umbValue: label}"));
        var menu = await Make("menuItem", "Menu Item", "icon-navigation", true, false,
            ("Content", Prop(text, "label", "Label")),
            ("Content", Prop(text, "link", "Link", "Leave empty when this item has a dropdown.")),
            ("Content", Prop(linkList, "children", "Dropdown links", "Add links here to make this item a dropdown.")));
        var menuList = await MakeDataType("Menu Item List", Block, "Umb.PropertyEditorUi.BlockList", Blocks(menu.Key, "{umbValue: label}"));
        var network = await MakeDataType("Social Network", Drop, "Umb.PropertyEditorUi.Dropdown",
            new() { ["multiple"] = false, ["items"] = new List<string> { "facebook", "x", "instagram", "linkedin", "youtube" } });
        var social = await Make("socialLink", "Social Link", "icon-share", true, false, ("Content", Prop(network, "network", "Network")), ("Content", Prop(text, "url", "Address", "Full address of the profile, https://...")));
        var socialList = await MakeDataType("Social Link List", Block, "Umb.PropertyEditorUi.BlockList", Blocks(social.Key, "{umbValue: network}"));

        await Make("siteSettings", "Site Settings", "icon-settings", false, true,
            ("Header", Prop(image, "logo", "Logo", "Used in the header and footer. Leave empty for the default logo.")),
            ("Header", Prop(text, "logoAlt", "Logo description")),
            ("Header", Prop(linkList, "topLinks", "Top bar links", "The small links in the green bar (also shown at the bottom of the mobile menu).")),
            ("Header", Prop(text, "languageLabel", "Language link text")),
            ("Header", Prop(text, "languageLink", "Language link address")),
            ("Header", Prop(menuList, "mainNav", "Main menu", "Add an item per menu entry. Give it dropdown links to make a dropdown.")),
            ("Footer", Prop(menuList, "footerNav", "Footer menu")),
            ("Footer", Prop(socialList, "socialLinks", "Social links")),
            ("Footer", Prop(text, "followLabel", "Follow us text")),
            ("Footer", Prop(text, "copyright", "Copyright line", "Use {year} for the current year.")),
            ("Texts", Prop(area, "uiText", "Website texts", "One per line as key = value. Change the text after the = sign. Do not change the key before it. Remove a line to go back to the default wording.")));
        log.LogInformation("Site Settings document types created");
    }

    static string Guid32() => Guid.NewGuid().ToString();

    static (JsonObject data, string key) Item(Guid typeKey, params (string alias, string editor, JsonNode? value)[] vals)
    {
        var key = Guid32();
        var o = new JsonObject { ["contentTypeKey"] = typeKey.ToString(), ["key"] = key, ["values"] = new JsonArray(vals.Select(v => (JsonNode)new JsonObject { ["editorAlias"] = v.editor, ["culture"] = null, ["segment"] = null, ["alias"] = v.alias, ["value"] = v.value }).ToArray()) };
        return (o, key);
    }

    static JsonNode List(IEnumerable<(JsonObject data, string key)> items)
    {
        var l = items.ToList();
        return new JsonObject
        {
            ["layout"] = new JsonObject { ["Umbraco.BlockList"] = new JsonArray(l.Select(i => (JsonNode)new JsonObject { ["contentKey"] = i.key, ["settingsKey"] = null }).ToArray()) },
            ["contentData"] = new JsonArray(l.Select(i => (JsonNode)i.data).ToArray()),
            ["settingsData"] = new JsonArray(),
            ["expose"] = new JsonArray(l.Select(i => (JsonNode)new JsonObject { ["contentKey"] = i.key, ["culture"] = null, ["segment"] = null }).ToArray())
        };
    }

    void CreateContent()
    {
        Guid K(string alias) => types.Get(alias)!.Key;
        var linkT = K("siteLink"); var menuT = K("menuItem"); var socT = K("socialLink");
        (JsonObject, string) L(string label, string link) => Item(linkT, ("label", TextBox, label), ("link", TextBox, link));
        (JsonObject, string) M(string label, string link, params (string, string)[] kids) =>
            Item(menuT, ("label", TextBox, label), ("link", TextBox, link), ("children", Block, kids.Length == 0 ? null : List(kids.Select(k => L(k.Item1, k.Item2)))));
        var who = new[] { ("About Early Childhood Week", "/about-us/"), ("About the Organizers", "/about-the-organizers/"), ("Partners", "/partners/"), ("Previous Editions", "/previous-editions/") };
        var where = new[] { ("Events", "/events/"), ("Offers", "/offers/") };

        var main = List(new[] { M("Home", "/"), M("Who we are", "", who), M("Resources", "/resources/"), M("Where to go", "", where), M("Pledge today", "/pledge-today/"), M("Content hub", "/content-hub/") });
        var foot = List(new[] { M("Home", "/"), M("Who we are", "", who), M("Resources", "/resources/"), M("Where to go", "", where), M("Pledge today", "/pledge-today/"), M("Content hub", "/content-hub/"), M("FAQ", "/faq/"), M("Contact us", "/contact-us/") });
        var top = List(new[] { L("Partner with us", "/partner-with-us/"), L("Contact us", "/contact-us/") });
        var soc = List(new[] { "facebook", "x", "instagram", "linkedin", "youtube" }.Select(n => Item(socT, ("network", Drop, JsonValue.Create("[\"" + n + "\"]")), ("url", TextBox, "#"))));

        var node = content.Create("Site Settings", Constants.System.Root, "siteSettings");
        node.SetValue("logoAlt", "Early Childhood Week 18.11 - 22.11. Led by Al Usra, part of wed, in collaboration with Abu Dhabi Early Childhood Authority, Year of Family");
        node.SetValue("topLinks", top.ToJsonString());
        node.SetValue("languageLabel", "عربي");
        node.SetValue("languageLink", "#");
        node.SetValue("mainNav", main.ToJsonString());
        node.SetValue("footerNav", foot.ToJsonString());
        node.SetValue("socialLinks", soc.ToJsonString());
        node.SetValue("followLabel", "Follow us:");
        node.SetValue("copyright", "© {year} All rights reserved.");
        node.SetValue("uiText", DefaultTexts);
        content.Save(node);
        var pub = content.Publish(node, ["*"]);
        log.LogInformation("Site Settings node created, published: {Ok}", pub.Success);
    }

    public const string DefaultTexts = """
home = Home
breadcrumbHome = Home
viewEvent = View event
readMore = Read more
viewOffer = View offer
search = Search
loadMoreEvents = Load more events
loadMore = Load more
noEvents = No events match your search.
noArticles = No articles match your search.
noOffers = No offers match your search.
selectEmirate = Select Emirate
selectDate = Select Date
selectPartner = Select Partner
selectEventType = Select Event Type
gridView = Grid View
calendarView = Calendar View
upcomingEvents = Upcoming events
pastEvents = Past events
noEventsOnDay = No events on this day.
sortBy = Sort by:
sortDefault = Default
sortNewest = Newest first
sortOldest = Oldest first
sortAz = A to Z
chipAll = All
chipOffers = Offers
chipDiscounts = Discounts
aboutEventTop = About
aboutEventBottom = This event
locationTop = Location &
locationBottom = Direction
getDirections = Get directions
viewOnMap = View on Map
dateTime = Date & time
location = Location
ageRange = Age range
accessibility = Accessibility
targetAudience = Target audience
partners = Partners
admission = Admission
registerNow = Register now
phoneNumber = Phone number
emailAddress = Email address
relatedTop = You might be
relatedBottom = interested in
relatedContentTop = Related
relatedContentBottom = content
shareThisPost = Share this post
registerHeading = Register for {name}
registerIntro = Tell us who is coming and we will send you a confirmation by email.
registerButton = Register now
registerThanks = Thank you for registering! Your registration has been received.
""";
}
