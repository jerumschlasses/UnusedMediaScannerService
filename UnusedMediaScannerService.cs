
using J2N.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Entities;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Persistence.Repositories;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Scoping;
using Umbraco.Extensions;
using UmbracoPublicWeb.models;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace UmbracoPublicWeb.services
{
    public static class EnumerableExtensions
    {
        public static IEnumerable<T> PrependRange<T>(this IEnumerable<T> source, IEnumerable<T> itemsToPrepend)
        {
            return itemsToPrepend.Concat(source);
        }
    }
    public class UnusedMediaScannerService
    {
        private readonly ILogger<UnusedMediaScannerService> _logger;
        private readonly IContentService _contentService;
        private readonly IMediaService _mediaService;
        private readonly IWebHostEnvironment _hostingEnvironment;
        private readonly IPublishedSnapshotAccessor _publishedSnapshotAccessor;
        private readonly IFileService _fileService;
        private readonly IScopeProvider _scopeProvider;
        private readonly IMediaRepository _mediaRepository;
        private readonly IEntityService _entityService;
        private readonly MediaUrlGeneratorCollection _mediaUrlGenerators;
        private readonly IMediaTypeService _mediaTypeService;

        public UnusedMediaScannerService(
            ILogger<UnusedMediaScannerService> logger,
            IContentService contentService,
            IMediaService mediaService,
            IMediaRepository mediaRepository,
            IPublishedSnapshotAccessor publishedSnapshotAccessor,
            IWebHostEnvironment hostingEnvironment,
            IScopeProvider scopeProvider,
            IEntityService entityService,
            IMediaTypeService mediaTypeService,
            MediaUrlGeneratorCollection mediaUrlGenerators
            )
        {
            _logger = logger;
            _contentService = contentService;
            _mediaService = mediaService;
            _mediaRepository = mediaRepository;
            _publishedSnapshotAccessor = publishedSnapshotAccessor;
            _hostingEnvironment = hostingEnvironment;
            _scopeProvider = scopeProvider;
            _entityService = entityService;
            _mediaUrlGenerators = mediaUrlGenerators;
            _mediaTypeService = mediaTypeService;

        }
        public (List<UnusedMediaResult> results, int totalMediaCount, int orphanCount) ScanMediaUsage(bool showAll)
        {
            _logger.LogInformation("ScanMediaUsage started (showAll: {ShowAll})", showAll);

            var results = new List<UnusedMediaResult>();
            var orphanCount = 0;
            var totalMediaCount = 0;

            var snapshot = _publishedSnapshotAccessor.TryGetPublishedSnapshot(out var snap)
                ? snap
                : throw new InvalidOperationException("Could not access published snapshot");

            var allContent = snapshot.Content.GetAtRoot().SelectMany(x => x.DescendantsOrSelf()).ToList();

            var allMedia = new List<IMedia>();
            var allMediaById = new Dictionary<int, IMedia>();
            var allMediaByKey = new Dictionary<Guid, IMedia>();
            var usedIds = new HashSet<int>();
            var baseUsageTypeById = new Dictionary<int, string>();
            var nodeNamesById = new Dictionary<int, List<string>>();
            var childrenByParentId = new Dictionary<int, List<IMedia>>();

            using var scope = _scopeProvider.CreateScope(autoComplete: true);

            // Load all media paged
            int pageSize = 1000;
            int pageIndex = 0;
            List<IEntitySlim> currentPage;
            do
            {
                currentPage = _entityService.GetPagedDescendants(
                    UmbracoConstants.System.Root,
                    UmbracoObjectTypes.Media,
                    pageIndex,
                    pageSize,
                    out _,
                    filter: null,
                    Ordering.By("SortOrder", Direction.Ascending)).ToList();

                foreach (var slim in currentPage)
                {
                    var media = _mediaService.GetById(slim.Id);
                    if (media != null && !media.Trashed)
                    {
                        allMedia.Add(media);
                        allMediaById[media.Id] = media;
                        allMediaByKey[media.Key] = media;
                    }
                }

                pageIndex++;
            } while (currentPage.Count == pageSize);

            totalMediaCount = allMedia.Count;

            // build in-memory children map
            foreach (var m in allMedia)
            {
                if (!childrenByParentId.TryGetValue(m.ParentId, out var list))
                    childrenByParentId[m.ParentId] = list = new List<IMedia>();
                list.Add(m);
            }

            var visitedFolders = new HashSet<int>();

            // scan content properties
            foreach (var content in allContent)
            {
                foreach (var prop in content.Properties)
                {
                    var valObj = prop.GetValue();
                    if (valObj == null) continue;

                    var valStr = valObj.ToString();
                    if (string.IsNullOrWhiteSpace(valStr)) continue;

                    foreach (var url in ExtractMediaUrlsFromHtml(valStr))
                    {
                        foreach (var media in allMedia)
                        {
                            var filePath = media.HasProperty("umbracoFile") ? media.GetValue("umbracoFile")?.ToString() : null;
                            if (string.IsNullOrWhiteSpace(filePath)) continue;

                            if (filePath.Contains(url, StringComparison.OrdinalIgnoreCase))
                            {
                                if (usedIds.Add(media.Id))
                                {
                                    baseUsageTypeById[media.Id] = "PathMatch";
                                    nodeNamesById[media.Id] = new List { content.Name };
                                }
                                else
                                {
                                    if (!nodeNamesById.TryGetValue(media.Id, out var list))
                                        nodeNamesById[media.Id] = list = new List();
                                    if (!list.Contains(content.Name)) list.Add(content.Name);
                                }
                            }
                        }
                    }


                    

                    try
                    {
                        // 1) ID-based references (MediaPicker3, BlockList, NestedContent that store numeric ids resolved in JSON)
                        foreach (var mediaId in ExtractMediaIdsFromJson(valStr, allMediaByKey))
                        {
                            if (!allMediaById.TryGetValue(mediaId, out var media)) continue;

                            if (usedIds.Add(media.Id))
                            {
                                baseUsageTypeById[media.Id] = "IDReference";
                                nodeNamesById[media.Id] = new List<string> { content.Name };
                            }
                            else
                            {
                                if (!nodeNamesById.TryGetValue(media.Id, out var nl))
                                    nodeNamesById[media.Id] = nl = new List<string>();
                                if (!nl.Contains(content.Name)) nl.Add(content.Name);
                            }

                            // if folder, mark descendants (in-memory)
                            if (IsFolder(media))
                            {
                                MarkDescendantsIterative(
                                    media.Id,
                                    usedIds,
                                    baseUsageTypeById,
                                    nodeNamesById,
                                    content.Name,
                                    childrenByParentId,
                                    visitedFolders);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "ExtractMediaIdsFromJson failed for content {ContentId} '{ContentName}', property '{PropertyAlias}'",
                            content.Id, content.Name, prop.Alias);
                    }

                    try
                    {
                        // 2) UDI references (umb://media/...)
                        foreach (var guid in ExtractUdis(valStr))
                        {
                            if (!allMediaByKey.TryGetValue(guid, out var media)) continue;

                            if (usedIds.Add(media.Id))
                            {
                                baseUsageTypeById[media.Id] = "UDI";
                                nodeNamesById[media.Id] = new List<string> { content.Name };
                            }
                            else
                            {
                                if (!nodeNamesById.TryGetValue(media.Id, out var nl))
                                    nodeNamesById[media.Id] = nl = new List<string>();
                                if (!nl.Contains(content.Name)) nl.Add(content.Name);
                            }

                            if (IsFolder(media))
                            {
                                MarkDescendantsIterative(
                                    media.Id,
                                    usedIds,
                                    baseUsageTypeById,
                                    nodeNamesById,
                                    content.Name,
                                    childrenByParentId,
                                    visitedFolders);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "ExtractUdis failed for content {ContentId} '{ContentName}', property '{PropertyAlias}'",
                            content.Id, content.Name, prop.Alias);
                    }

                    // 3) hardcoded /media/... paths and inline URLs handled elsewhere in your pipeline (you already had pathIndex/scannedPaths code in previous versions)
                }
            }

            // upward propagation (mark parent folders of used items)
            foreach (var media in allMedia)
            {
                if (!usedIds.Contains(media.Id)) continue;

                int? parentId = media.ParentId;
                while (parentId.HasValue && parentId != UmbracoConstants.System.Root)
                {
                    if (!usedIds.Contains(parentId.Value))
                    {
                        usedIds.Add(parentId.Value);
                        baseUsageTypeById[parentId.Value] = "ParentFolder";
                        // try to seed nodeNames for parent from child (if child had one)
                        if (nodeNamesById.TryGetValue(media.Id, out var childNodes))
                            nodeNamesById[parentId.Value] = new List<string>(childNodes);
                        else
                            nodeNamesById[parentId.Value] = new List<string> { $"Child:{media.Id}" };
                    }

                    if (!allMediaById.TryGetValue(parentId.Value, out var parent)) break;
                    parentId = parent.ParentId;
                }
            }

            // downward propagation (mark children if parent is used)
            foreach (var media in allMedia)
            {
                if (usedIds.Contains(media.Id))
                {
                    // call your existing helper with the exact signature it expects
                    MarkChildrenAsUsed(media.Id, childrenByParentId, usedIds, baseUsageTypeById, nodeNamesById);
                }
            }

            // build results
            foreach (var media in allMedia)
            {
                var isUsed = usedIds.Contains(media.Id);
                var usageType = baseUsageTypeById.TryGetValue(media.Id, out var type) ? type : "Unused";
                var linkedNodes = nodeNamesById.TryGetValue(media.Id, out var nodes) ? nodes.Distinct().ToList() : new List<string>();

                if (!isUsed) orphanCount++;

                if (showAll || !isUsed)
                {
                    results.Add(new UnusedMediaResult
                    {
                        Id = media.Id,
                        Name = media.Name,
                        FileType = GetFileType(media),
                        LastUpdated = media.UpdateDate.ToString("u"),
                        ParentFolder = media.ParentId > -1 ? _mediaService.GetById(media.ParentId)?.Name : null,
                        IsUsed = isUsed,
                        UsageType = usageType,
                        LinkedNodes = linkedNodes
                    });
                }

                if (!isUsed)
                    _logger.LogInformation("[Unused] Media {Id} ('{Name}') has no detected usage", media.Id, media.Name);
            }

            _logger.LogInformation("ScanMediaUsage finished. Total media: {Total}, Orphans: {Orphans}", totalMediaCount, orphanCount);
            return (results, totalMediaCount, orphanCount);
        }


        /// --- Helper Methods ---
        /// 
        private IEnumerable<Guid> ExtractUdis(string val)
        {
            var found = new HashSet<Guid>();

            if (string.IsNullOrWhiteSpace(val))
                return found;

            // 1) Fast regex pass over the raw string (handles {localLink:...}, plain umb://media/... and raw GUIDs)
            var umbRegex = new Regex(@"umb://media/([0-9a-fA-F\-]{36})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
            var guidRegex = new Regex(@"\b[0-9a-fA-F]{8}\-[0-9a-fA-F]{4}\-[0-9a-fA-F]{4}\-[0-9a-fA-F]{4}\-[0-9a-fA-F]{12}\b",
                                      RegexOptions.IgnoreCase | RegexOptions.Compiled);

            foreach (Match m in umbRegex.Matches(val))
                if (Guid.TryParse(m.Groups[1].Value, out var g1))
                    found.Add(g1);

            foreach (Match m in guidRegex.Matches(val))
                if (Guid.TryParse(m.Value, out var g2))
                    found.Add(g2);

            // 2) JSON-aware pass — parse JSON and look for string/guid tokens anywhere in the structure.
            try
            {
                var token = JToken.Parse(val);

                // If root is a Guid token (rare) or string, handle it
                if (token.Type == JTokenType.Guid)
                {
                    var g = token.Value<Guid>();
                    found.Add(g);
                }
                else if (token.Type == JTokenType.String)
                {
                    var s = token.Value<string>();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        foreach (Match m in umbRegex.Matches(s))
                            if (Guid.TryParse(m.Groups[1].Value, out var g3))
                                found.Add(g3);

                        foreach (Match m in guidRegex.Matches(s))
                            if (Guid.TryParse(m.Value, out var g4))
                                found.Add(g4);
                    }
                }

                // Walk all descendants via SelectTokens("$..*") to avoid the ambiguous Descendants/DescendantsAndSelf extension resolution
                foreach (var jt in token.SelectTokens("$..*"))
                {
                    if (jt == null) continue;

                    if (jt.Type == JTokenType.String)
                    {
                        var s = jt.Value<string>();
                        if (string.IsNullOrWhiteSpace(s)) continue;

                        foreach (Match m in umbRegex.Matches(s))
                            if (Guid.TryParse(m.Groups[1].Value, out var g5))
                                found.Add(g5);

                        foreach (Match m in guidRegex.Matches(s))
                            if (Guid.TryParse(m.Value, out var g6))
                                found.Add(g6);
                    }
                    else if (jt.Type == JTokenType.Guid)
                    {
                        var g = jt.Value<Guid>();
                        found.Add(g);
                    }
                }
            }
            catch (Exception ex)
            {
                // JSON parse can fail for arbitrary strings — that's normal; keep going
                _logger.LogDebug(ex, "ExtractUdis: JSON parse failed or value not JSON (that's OK): {Val}", val);
            }

            if (found.Count == 0)
                _logger.LogDebug("ExtractUdis: no UDIs found in value (len={Len})", val?.Length ?? 0);

            return found;
        }



        private void MarkChildrenAsUsed(int parentId, Dictionary<int, List<IMedia>> childrenByParentId, HashSet<int> usedIds, Dictionary<int, string> baseUsageTypeById, Dictionary<int, List<string>> nodeNamesById)
        {
            if (!childrenByParentId.TryGetValue(parentId, out var children)) return;

            foreach (var child in children)
            {
                if (!usedIds.Contains(child.Id))
                {
                    usedIds.Add(child.Id);
                    baseUsageTypeById[child.Id] = "FolderChild";
                    nodeNamesById[child.Id] = new List<string> { "ParentUsed" };
                    _logger.LogInformation("[DOWNWARD-PROP] Marked child {ChildId} as used because parent {ParentId} is used", child.Id, parentId);
                }

                MarkChildrenAsUsed(child.Id, childrenByParentId, usedIds, baseUsageTypeById, nodeNamesById);
            }
        }
        

        /// <summary>
        /// Extract all /media/... paths from string content
        /// </summary>
        private IEnumerable<string> ExtractMediaPaths(string val)
        {
            if (string.IsNullOrWhiteSpace(val)) yield break;

            var matches = Regex.Matches(val, @"/media/[^\s""')>]+", RegexOptions.IgnoreCase);
            foreach (Match match in matches) yield return match.Value;
        }

       

        private bool IsFolder(IMedia media)
        {
            if (media == null || media.ContentType == null) return false;

            // Built-in folder type
            if (media.ContentType.Alias.Equals(UmbracoConstants.Conventions.MediaTypes.Folder, StringComparison.OrdinalIgnoreCase))
                return true;

            // Fallback: treat as folder if no known file property exists
            var fileProps = new[] { "umbracoFile", "file", "image", "mediaFile" };
            return !fileProps.Any(p => media.HasProperty(p) && media.GetValue(p) != null);
        }

        private void MarkDescendantsIterative(
            int parentId,
            HashSet<int> usedIds,
            Dictionary<int, string> baseUsageTypeById,
            Dictionary<int, List<string>> nodeNamesById,
            string referencingNodeName,
            Dictionary<int, List<IMedia>> childrenByParentId,
            HashSet<int> visitedFolders)
        {
            if (!visitedFolders.Add(parentId))
                return; // Already processed

            var stack = new Stack<int>();
            stack.Push(parentId);

            while (stack.Count > 0)
            {
                var currentId = stack.Pop();

                if (!childrenByParentId.TryGetValue(currentId, out var children))
                    continue;

                foreach (var child in children)
                {
                    if (usedIds.Add(child.Id))
                    {
                        baseUsageTypeById[child.Id] = "FolderChild";

                        if (!nodeNamesById.TryGetValue(child.Id, out var list))
                            nodeNamesById[child.Id] = list = new List<string>();

                        if (!list.Contains(referencingNodeName))
                            list.Add(referencingNodeName);
                    }

                    if (IsFolder(child))
                        stack.Push(child.Id);
                }
            }
        }

        private string GetFileType(IMedia media)
        {
            var filePathRaw = media.HasProperty("umbracoFile") ? media.GetValue("umbracoFile")?.ToString() : null;
            if (string.IsNullOrWhiteSpace(filePathRaw)) return null;

            string filePath = null;

            if (filePathRaw.TrimStart().StartsWith("{"))
            {
                try
                {
                    var json = JsonDocument.Parse(filePathRaw);
                    if (json.RootElement.TryGetProperty("src", out var srcProp))
                    {
                        filePath = srcProp.GetString();
                    }
                }
                catch (System.Text.Json.JsonException ex)
                {
                    _logger.LogWarning(ex.ToString());
                    return null;
                }
            }
            else
            {
                filePath = filePathRaw;
            }

            return !string.IsNullOrWhiteSpace(filePath)
                ? Path.GetExtension(filePath)?.TrimStart('.').ToLowerInvariant()
                : null;
        }
        private static readonly string[] AllowedExtensions =
        {
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
            ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".tiff", ".svg"
        };

        private IEnumerable<string> ExtractMediaUrlsFromHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                yield break;

            // Match src or href attributes
            var regex = new Regex(@"(?:src|href)\s*=\s*[""']", RegexOptions.IgnoreCase);
            var matches = regex.Matches(html);

            foreach (Match match in matches)
            {
                var url = match.Groups["url"].Value;
                if (string.IsNullOrWhiteSpace(url))
                    continue;

                var ext = Path.GetExtension(url)?.ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(ext) && AllowedExtensions.Contains(ext))
                    yield return url;
            }
        }
        private IEnumerable<int> ExtractMediaIdsFromJson(string json, Dictionary<Guid, IMedia> allMediaByKey)
        {
            if (string.IsNullOrWhiteSpace(json))
                yield break;

            JToken token;
            try
            {
                token = JToken.Parse(json);
            }
            catch
            {
                yield break; // invalid JSON
            }

            // Check root token
            if (token.Type == JTokenType.String)
            {
                var str = token.Value<string>();
                if (TryGetMediaIdFromString(str, allMediaByKey, out var id))
                    yield return id;
            }

            // If token is a container, recursively look for strings
            if (token is JContainer container)
            {
                foreach (var child in container.DescendantsAndSelf())
                {
                    if (child.Type != JTokenType.String) continue;
                    var str = child.Value<string>();
                    if (TryGetMediaIdFromString(str, allMediaByKey, out var id))
                        yield return id;
                }
            }
        }

        private bool TryGetMediaIdFromString(string str, Dictionary<Guid, IMedia> allMediaByKey, out int mediaId)
        {
            mediaId = -1;
            if (string.IsNullOrWhiteSpace(str)) return false;

            if (str.StartsWith("umb://media/", StringComparison.OrdinalIgnoreCase))
            {
                var guidStr = str.Substring("umb://media/".Length);
                if (Guid.TryParse(guidStr, out var guid) && allMediaByKey.TryGetValue(guid, out var media))
                {
                    mediaId = media.Id;
                    return true;
                }
            }

            return false;
        }

        public List<MediaInfo> DeleteMediaItems(List<MediaInfo> mediaItems)
        {
            var deletedItems = new List<MediaInfo>();

            foreach (var mediaInfo in mediaItems)
            {
                try
                {
                    var media = _mediaService.GetById(mediaInfo.Id);
                    if (media != null)
                    {
                        _logger.LogInformation("Moving media to recycle bin: {Name} (ID: {Id})", media.Name, media.Id);
                        _mediaService.MoveToRecycleBin(media);
                        deletedItems.Add(mediaInfo);
                    }
                    else
                    {
                        _logger.LogWarning("Media not found for deletion: {Id}", mediaInfo.Id);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error deleting media item {Id}", mediaInfo.Id);
                }
            }

            return deletedItems;
        }
    }
}
