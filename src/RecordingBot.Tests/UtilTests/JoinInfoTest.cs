using Microsoft.Graph.Models;
using NUnit.Framework;
using RecordingBot.Services.Util;
using System;
using System.Net;

namespace RecordingBot.Tests.UtilTests
{
    [TestFixture]
    public class JoinInfoTest
    {
        private const string LONG_URL = "https://teams.microsoft.com/l/meetup-join/19:abc@thread.v2/0?context={\"Tid\":\"11111111-1111-1111-1111-111111111111\",\"Oid\":\"22222222-2222-2222-2222-222222222222\"}";

        [TestCase("https://teams.microsoft.com/meet/1234567890123?p=AbC123xyz", "AbC123xyz")]
        [TestCase("https://teams.microsoft.com/meet/1234567890123?p=AbC123xyz&anon=true#frag", "AbC123xyz")]
        [TestCase("https://teams.microsoft.com/meet/1234567890123?anon=true&p=AbC123xyz", "AbC123xyz")]
        [TestCase("https://teams.microsoft.com/meet/1234567890123?p=a+b%26c", "a+b&c")]
        public void ShortUrlIsParsed(string url, string passcode)
        {
            var (chatInfo, meetingInfo) = JoinInfo.ParseJoinURL(url);

            Assert.That(chatInfo, Is.Not.Null);
            Assert.That(chatInfo.ThreadId, Is.Null);
            var joinMeetingId = meetingInfo as JoinMeetingIdMeetingInfo;
            Assert.That(joinMeetingId, Is.Not.Null);
            Assert.That(joinMeetingId.JoinMeetingId, Is.EqualTo("1234567890123"));
            Assert.That(joinMeetingId.Passcode, Is.EqualTo(passcode));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LongUrlIsStillParsed(bool encoded)
        {
            var url = encoded ? LONG_URL.Replace("19:abc@thread.v2", "19%3aabc%40thread.v2").Split("context=")[0] + "context=" + WebUtility.UrlEncode(LONG_URL.Split("context=")[1]) : LONG_URL;

            var (chatInfo, meetingInfo) = JoinInfo.ParseJoinURL(url);

            Assert.That(chatInfo.ThreadId, Is.EqualTo("19:abc@thread.v2"));
            Assert.That((meetingInfo as OrganizerMeetingInfo)?.Organizer.User.Id, Is.EqualTo("22222222-2222-2222-2222-222222222222"));
        }

        [TestCase("https://teams.microsoft.com/meet/1234567890123")]
        [TestCase("https://teams.microsoft.com/meet/1234567890123?p=")]
        [TestCase("https://teams.microsoft.com/meet/abc?p=AbC123xyz")]
        [TestCase("https://example.com/meet/1234567890123?p=AbC123xyz")]
        public void InvalidUrlIsRejected(string url)
        {
            Assert.Throws<ArgumentException>(() => JoinInfo.ParseJoinURL(url));
        }
    }
}