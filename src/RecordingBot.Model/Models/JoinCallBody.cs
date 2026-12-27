namespace RecordingBot.Model.Models
{
    public class JoinCallBody
    {
        public string JoinURL { get; set; }
        /// <summary>
        /// Gets or sets the id of the tenant that hosts the meeting.
        /// Only used for short join URLs (https://teams.microsoft.com/meet/...),
        /// because they do not contain the tenant id. If not specified,
        /// the configured AadTenantId is used.
        /// </summary>
        public string TenantId { get; set; }
        /// <summary>
        /// Gets or sets the display name.
        /// Teams client does not allow changing of ones own display name.
        /// If display name is specified, we join as anonymous (guest) user
        /// with the specified display name.  This will put bot into lobby
        /// unless lobby bypass is disabled.
        /// Side note: if display name is specified, the bot will not have
        /// access to UnmixedAudioBuffer in the Skype Media libraries.
        /// </summary>
        public string DisplayName { get; set; }
    }
}
