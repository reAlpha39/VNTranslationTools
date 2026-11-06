using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using VNTextPatch.Shared.Util;

namespace VNTextPatch.Shared.Scripts.AdvHd
{
    public class AdvHdScript : IScript
    {
        public string Extension => ".ws2";

        private static readonly string[] NameControlCodes = { "%LC", "%LF", "%LR" };

        private byte[] _data;
        private bool _wideStrings;
        private readonly List<int> _addressOffsets = new List<int>();
        private readonly List<Range> _textRanges = new List<Range>();

        // Tsumugi: the six readers, in the order Load tries them: cp932 V1, V2, V3, then UTF-16LE V1, V2, V3.
        private static readonly string[] ReaderNames = { "cp932-1", "cp932-2", "cp932-3", "utf16-1", "utf16-2", "utf16-3" };

        public void Load(ScriptLocation location)
        {
            _data = File.ReadAllBytes(location.ToFilePath());

            // Tsumugi: AdvHD 2.x (engine 2.1.x) stores script strings as UTF-16LE where 1.9.x uses cp932, so the string
            // width is a flag on the same three disassemblers. Unpinned (AdvHdReader empty), every reader is tried, the
            // first that reaches the end of the file is the one used (exactly the order this method always had) and
            // every one that reached it is reported. AdvHdReader pins one reader: only it is tried.
            int pinned = PinnedReader();
            List<int> accepted = new List<int>();
            for (int reader = 0; reader < ReaderNames.Length; reader++)
            {
                if (pinned >= 0 && reader != pinned)
                    continue;

                List<int> addressOffsets = new List<int>();
                List<Range> textRanges = new List<Range>();
                if (!TryReader(reader >= 3, reader % 3, addressOffsets, textRanges))
                    continue;

                if (accepted.Count == 0)
                {
                    _wideStrings = reader >= 3;
                    _addressOffsets.Clear();
                    _addressOffsets.AddRange(addressOffsets);
                    _textRanges.Clear();
                    _textRanges.AddRange(textRanges);
                }
                accepted.Add(reader);
            }

            if (accepted.Count == 0)
                throw new InvalidDataException("Failed to read file");

            System.Console.Out.WriteLine(
                "AdvHdReaders: " + Path.GetFileName(location.ToFilePath()) +
                " used=" + ReaderNames[accepted[0]] +
                " accepted=" + string.Join(",", accepted.Select(r => ReaderNames[r])));
        }

        private static int PinnedReader()
        {
            string value = ConfigurationManager.AppSettings["AdvHdReader"];
            if (string.IsNullOrWhiteSpace(value))
                return -1;

            int reader = System.Array.IndexOf(ReaderNames, value.Trim());
            if (reader < 0)
                throw new InvalidDataException(
                    "Invalid AdvHdReader value '" + value + "'; valid values are " + string.Join(", ", ReaderNames) + " (or empty)");
            return reader;
        }

        private bool TryReader(bool wideStrings, int version, List<int> addressOffsets, List<Range> textRanges)
        {
            Stream stream = new MemoryStream(_data);
            AdvHdDisassemblerBase disassembler;
            switch (version)
            {
                case 0:
                    disassembler = new AdvHdDisassemblerV1(stream, wideStrings);
                    break;
                case 1:
                    disassembler = new AdvHdDisassemblerV2(stream, wideStrings);
                    break;
                default:
                    disassembler = new AdvHdDisassemblerV3(stream, wideStrings);
                    break;
            }

            disassembler.AddressEncountered += o => addressOffsets.Add(o);
            disassembler.TextEncountered += r => textRanges.Add(r);
            try
            {
                disassembler.Disassemble();
            }
            catch
            {
                return false;
            }
            return true;
        }

        private string ReadString(Range range)
        {
            return _wideStrings
                ? System.Text.Encoding.Unicode.GetString(_data, range.Offset, range.Length - 2)
                : StringUtil.SjisEncoding.GetString(_data, range.Offset, range.Length - 1);
        }

        public IEnumerable<ScriptString> GetStrings()
        {
            foreach (Range range in _textRanges)
            {
                string text = ReadString(range);
                text = RemoveControlCodes(text, range.Type);
                if (!string.IsNullOrWhiteSpace(text))
                    yield return new ScriptString(text, range.Type);
            }
        }

        public void WritePatched(IEnumerable<ScriptString> strings, ScriptLocation location)
        {
            using Stream inputStream = new MemoryStream(_data);
            using Stream outputStream = File.Open(location.ToFilePath(), FileMode.Create, FileAccess.Write);
            BinaryPatcher patcher = new BinaryPatcher(inputStream, outputStream);

            using IEnumerator<ScriptString> stringEnumerator = strings.GetEnumerator();
            foreach (Range range in _textRanges)
            {
                string origText = ReadString(range);
                if (string.IsNullOrWhiteSpace(RemoveControlCodes(origText, range.Type)))
                    continue;

                if (!stringEnumerator.MoveNext())
                    throw new InvalidDataException("Not enough strings in translation");

                string newText = stringEnumerator.Current.Text;
                if (range.Type == ScriptStringType.Message)
                    newText = MonospaceWordWrapper.Default.Wrap(newText);

                newText = AddControlCodes(origText, newText, range.Type);

                patcher.CopyUpTo(range.Offset);
                if (_wideStrings)
                    patcher.ReplaceZeroTerminatedUtf16String(newText);
                else
                    patcher.ReplaceZeroTerminatedSjisString(newText);
            }

            if (stringEnumerator.MoveNext())
                throw new InvalidDataException("Too many strings in translation");

            patcher.CopyUpTo((int)inputStream.Length);

            foreach (int offset in _addressOffsets)
            {
                patcher.PatchAddress(offset);
            }
        }

        private static string RemoveControlCodes(string text, ScriptStringType type)
        {
            switch (type)
            {
                case ScriptStringType.CharacterName:
                    foreach (string controlCode in NameControlCodes)
                    {
                        text = text.Replace(controlCode, "");
                    }
                    break;

                case ScriptStringType.Message:
                    text = Regex.Replace(text, @"(?:%\w+)+$", "");
                    text = text.Replace("\\n", "\r\n");
                    break;
            }
            return text;
        }

        private static string AddControlCodes(string origText, string newText, ScriptStringType type)
        {
            switch (type)
            {
                case ScriptStringType.CharacterName:
                    foreach (string controlCode in NameControlCodes)
                    {
                        if (origText.StartsWith(controlCode))
                        {
                            newText = controlCode + newText;
                            break;
                        }
                    }
                    break;

                case ScriptStringType.Message:
                    Match match = Regex.Match(origText, @"(?:%\w+)+$");
                    if (match.Success)
                        newText += match.Value;

                    newText = newText.Replace("\r\n", " \\n");      // Add space to avoid end-of-line characters getting cut off while message builds up
                    break;
            }
            return newText;
        }
    }
}
