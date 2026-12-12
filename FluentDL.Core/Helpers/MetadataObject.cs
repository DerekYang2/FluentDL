#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using FluentDL.Core.Helpers;
using FluentDL.Models;
using TagLib;

namespace FluentDL.Helpers
{
    public class MetadataObject
    {
        public string[]? AlbumArtists
        {
            get;
            set;
        }

        public string? AlbumName
        {
            get;
            set;
        }

        public string[]? Artists
        {
            get;
            set;
        }

        public string? Title
        {
            get;
            set;
        }

        public string[]? Genres
        {
            get;
            set;
        }

        public DateTime? ReleaseDate
        {
            get;
            set;
        }

        public string? Isrc
        {
            get;
            set;
        }

        public string? Upc
        {
            get;
            set;
        }

        public string? Url
        {
            get;
            set;
        }

        public int? TrackNumber
        {
            get;
            set;
        }

        public int? TrackTotal
        {
            get;
            set;
        }

        public string? AlbumArtPath
        {
            get;
            set;
        }

        public string? FilePath
        {
            get;
            internal set;
        }

        public string? Codec
        {
            get;
            internal set;
        }

        public int Duration
        {
            get;
            internal set;
        }

        public int AudioBitrate { get; internal set; }
        public int AudioChannels { get; internal set;  }
        public int AudioSampleRate { get; internal set; }
        public int BitsPerSample { get; internal set;  }

        public MetadataObject(string filePath)
        {
            FilePath = filePath;
            using TagLib.File tfile = TagLib.File.Create(filePath);
            tfile.Mode = TagLib.File.AccessMode.Closed;

            // Set codec
            foreach (var codec in tfile.Properties.Codecs)
            {
                if (codec.MediaTypes == TagLib.MediaTypes.Audio)
                {
                    Codec = codec.Description;
                    break;
                }
            }

            // Set duration
            Duration = (int)Math.Round(tfile.Properties.Duration.TotalSeconds);

            AlbumArtists = tfile.Tag.AlbumArtists;
            AlbumName = tfile.Tag.Album;
            Artists = tfile.Tag.Performers;
            Title = tfile.Tag.Title;
            Genres = tfile.Tag.Genres;
            Isrc = GetISRC(tfile);
            TrackNumber = Convert.ToInt32(tfile.Tag.Track);
            TrackTotal = Convert.ToInt32(tfile.Tag.TrackCount);
            if (tfile.Tag.Year != 0)
            {
                ReleaseDate = new DateTime(Convert.ToInt32(tfile.Tag.Year), 1, 1); // Default to January 1st if only year is provided
            }
            AudioBitrate = tfile.Properties.AudioBitrate;
            AudioChannels = tfile.Properties.AudioChannels;
            AudioSampleRate = tfile.Properties.AudioSampleRate;
            BitsPerSample = tfile.Properties.BitsPerSample;

            var ext = Path.GetExtension(tfile.Name).ToLowerInvariant();
            if (ext is ".flac" or ".ogg" or ".opus") // FLAC, OGG, and OPUS files use XiphComments
            {
                var custom = (TagLib.Ogg.XiphComment?)tfile.GetTag(TagLib.TagTypes.Xiph);
                if (custom != null)
                {
                    // Release Date tag
                    if (DateTime.TryParse(custom.GetFirstField("DATE"), out var date))
                    {
                        ReleaseDate = date;
                    }

                    // UPC and URL tags
                    Upc = custom.GetFirstField("UPC");
                    Url = custom.GetFirstField("URL");
                }
            }
            else if (ext == ".mp3")
            {
                var custom = (TagLib.Id3v2.Tag?)tfile.GetTag(TagTypes.Id3v2, true);
                if (custom != null)
                {
                    // Release Date tag
                    if (DateTime.TryParse(custom.GetTextAsString("TDRL"), out var date))
                    {
                        ReleaseDate = date;
                    }

                    Url = custom.GetTextAsString("WOAS");
                }
            }
            else if (ext is ".m4a" or ".mp4")
            {
                var apple = (TagLib.Mpeg4.AppleTag?)tfile.GetTag(TagTypes.Apple);
                Url = apple?.GetDashBox("com.apple.iTunes", "URL");
            }
        }

        // Inside MetadataObject
        public byte[]? GetAlbumArt()
        {
            try
            {
                using var tfile = TagLib.File.Create(FilePath);
                tfile.Mode = TagLib.File.AccessMode.Closed;

                IPicture[] pictures = tfile.Tag.Pictures;
                byte[]? albumArt = null;
                if (pictures.Length > 0)
                {
                    // Get front cover
                    albumArt = pictures[0].Data.Data; // Default to first picture
                    foreach (var picture in pictures) // Find front cover if possible
                    {
                        if (picture.Type == PictureType.FrontCover)
                        {
                            albumArt = picture.Data.Data;
                            break;
                        }
                    }
                }
                return albumArt;
            } catch (Exception e)
            {
                Debug.WriteLine(e.ToString());
                return null;
            }
        }

        public async Task SaveAsync()
        {
            try 
            { 
                using var tfile = TagLib.File.Create(FilePath);
                tfile.Mode = TagLib.File.AccessMode.Write;
                tfile.Tag.AlbumArtists = AlbumArtists;
                tfile.Tag.Album = AlbumName;
                tfile.Tag.Performers = Artists;
                tfile.Tag.Title = Title;
                tfile.Tag.Genres = Genres;
                tfile.Tag.ISRC = Isrc;
                if (TrackNumber is > 0)
                    tfile.Tag.Track = Convert.ToUInt32(TrackNumber.Value);
                if (TrackTotal is > 0)
                    tfile.Tag.TrackCount = Convert.ToUInt32(TrackTotal.Value);

                // CUSTOM TAGS: https://wiki.hydrogenaud.io/index.php?title=Tag_Mapping

                var ext = Path.GetExtension(tfile.Name).ToLowerInvariant();
                if (ext is ".flac" or ".ogg" or ".opus")
                {
                    var custom = (TagLib.Ogg.XiphComment)tfile.GetTag(TagLib.TagTypes.Xiph, true);

                    // Override TRACKNUMBER tag again to prevent using "two-digit zero-filled value"
                    // See https://github.com/mono/taglib-sharp/pull/240 where this change was introduced in taglib-sharp v2.3
                    if (TrackNumber is > 0)
                        custom.SetField("TRACKNUMBER", Convert.ToUInt32(TrackNumber.Value));

                    // Set Date fields
                    var releaseDateString = ReleaseDate?.ToString("yyyy-MM-dd") ?? "";
                    if (!string.IsNullOrWhiteSpace(releaseDateString))
                    {
                        // Release Year tag (The "tfile.Tag.Year" field actually writes to the DATE tag, so use custom tag)
                        custom.SetField("YEAR", releaseDateString.Substring(0, 4));

                        // Release Date tag
                        custom.SetField("DATE", releaseDateString);
                    }

                    // UPC tag
                    if (Upc != null)
                        custom.SetField("UPC", Upc);
                    if (Url != null)
                        custom.SetField("URL", Url);
                }
                else if (ext == ".mp3")
                {
                    var custom = (TagLib.Id3v2.Tag)tfile.GetTag(TagTypes.Id3v2, true);

                    // Set single year
                    tfile.Tag.Year = Convert.ToUInt32(ReleaseDate?.Year ?? 0);

                    // Set the full release date
                    var releaseDateString = ReleaseDate?.ToString("yyyy-MM-dd") ?? "";
                    if (!string.IsNullOrWhiteSpace(releaseDateString))
                    {
                        custom.SetTextFrame("TDRL", releaseDateString);
                    }

                    if (TrackNumber is > 0)
                        custom.SetNumberFrame("TRCK", Convert.ToUInt32(TrackNumber.Value), tfile.Tag.TrackCount);

                    // SRC URL
                    if (Url != null)
                        custom.SetTextFrame("WOAS", Url);
                }
                else if (ext is ".m4a" or ".mp4")
                {
                    tfile.Tag.Year = Convert.ToUInt32(ReleaseDate?.Year ?? 0);
                    if (Url != null)
                    {
                        var apple = (TagLib.Mpeg4.AppleTag)tfile.GetTag(TagTypes.Apple, true);
                        apple.SetDashBox("com.apple.iTunes", "URL", Url);
                    }
                }
                else
                {
                    tfile.Tag.Year = Convert.ToUInt32(ReleaseDate?.Year ?? 0);
                }

                // Cover art load/download is isolated so network or 404 failures never drop text tags.
                byte[]? albumArt = null;
                if (!string.IsNullOrWhiteSpace(AlbumArtPath))
                {
                    try
                    {
                        if (System.IO.File.Exists(AlbumArtPath))
                        {
                            albumArt = await System.IO.File.ReadAllBytesAsync(AlbumArtPath);
                        }
                        else
                        {
                            albumArt = await WebDownloads.TryGetCoverBytesAsync(AlbumArtPath);
                        }
                    }
                    catch (Exception coverEx)
                    {
                        Debug.WriteLine("Cover art load skipped: " + coverEx.Message);
                    }
                }

                if (albumArt != null && albumArt.Length > 0) // Save cover art if it exists
                {
                    var mimeType = IsPng(albumArt) ? System.Net.Mime.MediaTypeNames.Image.Png : System.Net.Mime.MediaTypeNames.Image.Jpeg;
                    if (ext is ".ogg" or ".opus")
                    {
                        var custom = (TagLib.Ogg.XiphComment)tfile.GetTag(TagLib.TagTypes.Xiph, true);

                        TagLib.Flac.Picture pic = new TagLib.Flac.Picture(new Picture(albumArt)) { MimeType = mimeType, Type = PictureType.FrontCover };
                        TagLib.ByteVector picData = pic.Render();


                        custom.SetField("METADATA_BLOCK_PICTURE", Convert.ToBase64String(picData.Data));
                    }
                    else
                    {
                        TagLib.Id3v2.AttachmentFrame pic = new TagLib.Id3v2.AttachmentFrame { TextEncoding = StringType.Latin1, MimeType = mimeType, Type = PictureType.FrontCover, Data = albumArt };
                        // Save cover art to FLAC/MP3/M4A file.
                        tfile.Tag.Pictures = new IPicture[] { pic };
                    }
                }


                await Task.Run(tfile.Save);
            }
            catch (Exception e)
            {
                Debug.WriteLine("FAILED TO SAVE METADATA: " + e.Message);
            }
        }

        /// <summary>Reads only the embedded ISRC audio tag, without falling back to filename parsing.</summary>
        public static string? ReadEmbeddedIsrc(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
                return null;

            try
            {
                using var tfile = TagLib.File.Create(filePath);
                tfile.Mode = TagLib.File.AccessMode.Closed;
                return string.IsNullOrWhiteSpace(tfile.Tag.ISRC) ? null : tfile.Tag.ISRC.Trim();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Directly patches only the embedded ISRC and/or provenance URL tag without re-saving unrelated fields
        /// (preserving exact release date formatting, embedded pictures, and never scraping ISRC from filenames).
        /// </summary>
        public static Task PatchTagsDirectAsync(string filePath, string? isrcToSet, string? urlToSet)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
                return Task.CompletedTask;
            if (string.IsNullOrWhiteSpace(isrcToSet) && string.IsNullOrWhiteSpace(urlToSet))
                return Task.CompletedTask;

            return Task.Run(() =>
            {
                using var tfile = TagLib.File.Create(filePath);
                tfile.Mode = TagLib.File.AccessMode.Write;
                var changed = false;

                if (!string.IsNullOrWhiteSpace(isrcToSet))
                {
                    var normalizedIsrc = isrcToSet.Trim().ToUpperInvariant();
                    if (!string.Equals(tfile.Tag.ISRC?.Trim(), normalizedIsrc, StringComparison.OrdinalIgnoreCase))
                    {
                        tfile.Tag.ISRC = normalizedIsrc;
                        changed = true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(urlToSet))
                {
                    var normalizedUrl = urlToSet.Trim();
                    var ext = Path.GetExtension(tfile.Name).ToLowerInvariant();
                    if (ext is ".flac" or ".ogg" or ".opus")
                    {
                        var custom = (TagLib.Ogg.XiphComment)tfile.GetTag(TagLib.TagTypes.Xiph, true);
                        if (!string.Equals(custom.GetFirstField("URL"), normalizedUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            custom.SetField("URL", normalizedUrl);
                            changed = true;
                        }
                    }
                    else if (ext == ".mp3")
                    {
                        var custom = (TagLib.Id3v2.Tag)tfile.GetTag(TagTypes.Id3v2, true);
                        if (!string.Equals(custom.GetTextAsString("WOAS"), normalizedUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            custom.SetTextFrame("WOAS", normalizedUrl);
                            changed = true;
                        }
                    }
                    else if (ext is ".m4a" or ".mp4")
                    {
                        var apple = (TagLib.Mpeg4.AppleTag)tfile.GetTag(TagTypes.Apple, true);
                        if (!string.Equals(apple.GetDashBox("com.apple.iTunes", "URL"), normalizedUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            apple.SetDashBox("com.apple.iTunes", "URL", normalizedUrl);
                            changed = true;
                        }
                    }
                }

                if (changed)
                    tfile.Save();
            });
        }

        private static bool IsPng(byte[] bytes) =>
            bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

        private static string? GetISRC(TagLib.File track)
        {
            if (track.Tag.ISRC != null)
            {
                return track.Tag.ISRC;
            }

            // Attempt to get from filename
            var fileName = track.Name;
            if (fileName != null)
            {
                var isrc = Regex.Match(fileName.Replace("-", ""), @"[A-Z]{2}[A-Z0-9]{3}\d{2}\d{5}").Value;
                if (isrc.Length == 12)
                {
                    return isrc;
                }
            }

            return null;
        }

        public ObservableCollection<MetadataPair> GetMetadataPairCollection()
        {
            return new ObservableCollection<MetadataPair>
            {
                new() { Key = "Title", Value = Title },
                new() { Key = "Contributing artists", Value = string.Join(";", Artists ?? Array.Empty<string>()) },
                new() { Key = "Genre", Value = string.Join(";", Genres ?? Array.Empty<string>()) },
                new() { Key = "Album", Value = AlbumName },
                new() { Key = "Album artist", Value = string.Join(";", AlbumArtists ?? Array.Empty<string>()) },
                new() { Key = "ISRC", Value = Isrc },
                new() { Key = "Date", Value = ReleaseDate?.ToString("yyyy-MM-dd") },
                new() { Key = "Track number", Value = TrackNumber.ToString() },
                new() { Key = "Track total", Value = TrackTotal.ToString() }
            };
        }

        public void SetFields(ObservableCollection<MetadataPair> collection)
        {
            foreach (var pair in collection)
            {
                if (string.IsNullOrWhiteSpace(pair.Value)) continue;

                switch (pair.Key)
                {
                    case "Title":
                        Title = pair.Value;
                        break;
                    case "Contributing artists":
                        // split and trim each item
                        Artists = (pair.Value.Contains(";") ? pair.Value.Split(";") : pair.Value.Split(",")).Select(x => x.Trim()).ToArray();
                        break;
                    case "Genre":
                        Genres = (pair.Value.Contains(";") ? pair.Value.Split(";") : pair.Value.Split(",")).Select(x => x.Trim()).ToArray();
                        break;
                    case "Album":
                        AlbumName = pair.Value;
                        break;
                    case "Album artist":
                        AlbumArtists = (pair.Value.Contains(";") ? pair.Value.Split(";") : pair.Value.Split(",")).Select(x => x.Trim()).ToArray();
                        break;
                    case "ISRC":
                        Isrc = pair.Value;
                        break;
                    case "Date":
                        if (pair.Value.Length == 4 && int.TryParse(pair.Value, out var year))
                        {
                            ReleaseDate = new DateTime(year, 1, 1); // Assume January 1st if only year is provided
                        }
                        else if (DateTime.TryParse(pair.Value, out var date))
                        {
                            ReleaseDate = date;
                        }

                        break;
                    case "Track number":
                        TrackNumber = Convert.ToInt32(pair.Value);
                        break;
                    case "Track total":
                        TrackTotal = Convert.ToInt32(pair.Value);
                        break;
                }
            }
        }
    }
}