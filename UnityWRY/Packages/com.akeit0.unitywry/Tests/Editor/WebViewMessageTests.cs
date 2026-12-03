using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace UnityWry.Tests
{
    public sealed class WebViewMessageTests
    {
        private const string Prefix = "\u001euw:";
        private static WebViewMessage Parse(string frame)
        {
            char[] scratch = Array.Empty<char>();
            return WebViewMessage.Parse(frame.AsMemory(), ref scratch);
        }

        private static WebViewMessage Message(string json) => Parse(Prefix + "\"value\"\n" + json);

        private enum PageState : ulong { Ready = ulong.MaxValue }

        [Serializable] private sealed class EmptyDto { }
        [Serializable] private sealed class NonSerializedDto { [NonSerialized] public int Value = 1; }

        [Test]
        public void NumericEnumsAndCharactersRoundTrip()
        {
            string number = Json.Serialize(PageState.Ready);
            Assert.AreEqual("18446744073709551615", number);
            Assert.AreEqual(PageState.Ready, Message(number).As<PageState?>());
            string character = Json.Serialize('\n');
            Assert.AreEqual("\"\\n\"", character);
            Assert.AreEqual('\n', Message(character).As<char>());
        }

        [Test]
        public void UnsupportedPayloadsFailInsteadOfDisappearing()
        {
            Assert.Throws<NotSupportedException>(() => Json.Serialize(new { Count = 1 }));
            Assert.Throws<NotSupportedException>(() => Json.Serialize(new Dictionary<string, int> { ["count"] = 1 }));
            Assert.Throws<NotSupportedException>(() => Json.Serialize(new NonSerializedDto()));
            Assert.AreEqual("{}", Json.Serialize(new EmptyDto()));
        }

        [Test]
        public void RawJsonAndEscapedRawTextAreNotTyped()
        {
            const string json = "{\"type\":\"value\",\"data\":\"42\"}";
            Assert.That(Parse(json).IsTyped, Is.False);
            Assert.That(Parse(json).Raw.ToString(), Is.EqualTo(json));
            string raw = Prefix + "\"value\"\n42\0";
            var escaped = Parse(Prefix + "\n" + Json.String(raw));
            Assert.That(escaped.IsTyped, Is.False);
            Assert.That(escaped.Raw.ToString(), Is.EqualTo(raw));
        }

        [Test]
        public void TypeAndPayloadDecodeIndependently()
        {
            const string name = "quote\"\n\0\U0001F310";
            var message = Parse(Prefix + Json.String(name) + "\n" + Json.String("a\n\tb"));
            Assert.That(message.Type.ToString(), Is.EqualTo(name));
            Assert.That(message.As<string>(), Is.EqualTo("a\n\tb"));
            Assert.That(Message("1.25").As<float>(), Is.EqualTo(1.25f));
            Assert.That(Message("false").As<bool>(), Is.False);
            Assert.That(Message("null").As<float?>(), Is.Null);
            Assert.Throws<FormatException>(() => Message("\"1.25\"").As<float>());
        }

        [Test]
        public void ArraysAndListsRoundTrip()
        {
            var array = new[] { 1, 2, 3 };
            var list = new List<string> { "a\n", "b\"" };
            Assert.That(Message(Json.Serialize(array)).As<int[]>(), Is.EqualTo(array));
            Assert.That(Message(Json.Serialize(list)).As<List<string>>(), Is.EqualTo(list));
        }

        [Test]
        public void IdenticalSubscriptionsAreIndependent()
        {
            var channel = new WebViewMessages(() => true, _ => true);
            int sum = 0;
            Action<int> add = value => sum += value;
            var first = channel.Subscribe("value", add);
            var second = channel.Subscribe("value", add);
            channel.Dispatch((Prefix + "\"value\"\n2").AsMemory());
            first.Dispose();
            first.Dispose();
            channel.Dispatch((Prefix + "\"value\"\n3").AsMemory());
            second.Dispose();
            Assert.That(sum, Is.EqualTo(7));
            Assert.That(channel.HasListeners, Is.False);
        }

        [Test]
        public void NamedDispatchBorrowsPayloadWithoutAllocatingAfterWarmup()
        {
            var channel = new WebViewMessages(() => true, _ => true);
            char[] buffer = (Prefix + "\"va\\u006cue\"\n123").ToCharArray();
            int sum = 0;
            using var subscription = channel.SubscribeJson("value", json => sum += json[2] - '0');
            for (int i = 0; i < 128; i++) channel.Dispatch(buffer);
            sum = 0;
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1024; i++)
            {
                buffer[buffer.Length - 1] = (char)('0' + (i & 1));
                channel.Dispatch(buffer);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.That(sum, Is.EqualTo(512));
            Assert.That(allocated, Is.Zero);
        }

        [Test]
        public void NestedDispatchPreservesOuterEscapedName()
        {
            var channel = new WebViewMessages(() => true, _ => true);
            string seen = null;
            channel.Received += message =>
            {
                if (message.Data.SequenceEqual("1".AsSpan()))
                {
                    channel.Dispatch((Prefix + "\"\\u0062\"\n2").AsMemory());
                    seen = message.Type.ToString();
                }
            };
            int calls = 0;
            using var subscription = channel.Subscribe("a", () => calls++);
            channel.Dispatch((Prefix + "\"\\u0061\"\n1").AsMemory());
            Assert.That(seen, Is.EqualTo("a"));
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void SendAndBatchConsumeOnlyTheSuppliedSlice()
        {
            var scripts = new List<string>();
            var channel = new WebViewMessages(() => true, script => { scripts.Add(script); return true; });
            Span<char> buffer = stackalloc char[] { 'x', '1', '2', 'x' };
            Span<char> json = buffer.Slice(1, 2);
            var batch = new WebViewMessageBatch();
            channel.SendJson("a", json);
            batch.AddJson("b", json);
            json[0] = '3';
            batch.AddJson("b", json);
            channel.SendBatch(batch);
            batch.Clear();
            json.Fill('0');
            Assert.That(scripts, Is.EqualTo(new[] { "[\"a\",\"12\"],", "[\"b\",\"12\"],[\"b\",\"32\"]," }));
        }

        [Test]
        public void OutboundJsonPreservesUtf16AndRejectsNonFiniteScalars()
        {
            const string text = "quote\"\\\n\ud800";
            string json = Json.Serialize(text);
            Assert.That(json, Does.EndWith("\\ud800\""));
            Assert.That(Message(json).As<string>(), Is.EqualTo(text));
            Assert.Throws<ArgumentOutOfRangeException>(() => Json.Serialize(float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => Json.Serialize(double.PositiveInfinity));
            Assert.Throws<ArgumentOutOfRangeException>(() => Json.Serialize(new[] { 1.0, double.NegativeInfinity }));
            var words = new[] { "\"NaN\"", "Infinity" };
            Assert.That(Message(Json.Serialize(words)).As<string[]>(), Is.EqualTo(words));
        }
    }
}
