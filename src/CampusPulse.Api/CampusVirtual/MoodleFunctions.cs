using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The Moodle web service functions the API may call with a student's token (CampusPulse-ro/api#86), moved unchanged
/// from mobile's <c>src/campusVirtual/client.ts</c>. The token is full access to the student's Campus Virtual account,
/// so every call goes through one of two explicit lists, checked at the moment of the call (<see cref="MoodleClient"/>):
/// <list type="bullet">
/// <item><see cref="Read"/>: read freely; they change nothing on Campus Virtual;</item>
/// <item><see cref="Write"/>: each runs only from an explicit request of the student, after the API has checked, from a
/// fresh read, that Moodle allows it and that the input fits the activity's rules; Moodle's answer is checked
/// (<c>exception</c>, <c>status: false</c> and any warning are failures) and the data read again.</item>
/// </list>
/// Never add, to either list (<see cref="Never"/> also refuses them at the call):
/// <list type="bullet">
/// <item><c>tool_mobile_call_external_functions</c>: it calls other functions, bypassing both lists;</item>
/// <item><c>tool_mobile_get_autologin_key</c>: it turns the token into a logged-in browser session;</item>
/// <item>anything that changes the account, password, profile, preferences or privacy data;</item>
/// <item>any <c>*_view_*</c> function: they look harmless but record views and activity completion. The one exception is
/// <see cref="QuizViewAttempt"/>, the only call that moves a sequential quiz attempt to its next page (<see cref="IsNever"/>
/// lets exactly that name through).</item>
/// </list>
/// Every function is here with the reason the API calls it; a new one comes with its own.
/// </summary>
public static partial class MoodleFunctions
{
    public const string SiteInfo = "core_webservice_get_site_info";
    public const string ActionEvents = "core_calendar_get_action_events_by_timesort";
    public const string CompletionStatus = "core_completion_get_activities_completion_status";
    public const string Assignments = "mod_assign_get_assignments";
    /// <summary>One assignment and the student's submission, attempts and feedback. When it shows the student feedback (a
    /// graded attempt, or comments without a grade) Moodle logs "feedback viewed" for them: only the student's own request
    /// reads it (<see cref="SideEffectReads"/>).</summary>
    public const string SubmissionStatus = "mod_assign_get_submission_status";

    /// <summary>A course's "Activities overview" for one kind of activity (here assignments): each one's submission status,
    /// as Moodle's own label in the student's language. Logs nothing (measured on the lab): the poller's hand-in counts
    /// (CampusPulse-ro/api#112).</summary>
    public const string CourseOverview = "core_courseformat_get_overview_information";

    /// <summary>Only to read the student's own record: the email, so a token is kept only for the linked UPT account
    /// (exactly, not by its username), and the cohort code (<c>institution</c>, <c>l_ac_ctien_2023</c>), the student's
    /// study year for the courses list. <see cref="MoodleClient"/> sends it only as <c>field=id</c> with one value, the
    /// token's own site user id. Anything else it could look up (another user, by email or username) is refused before
    /// it goes out.</summary>
    public const string OwnUser = "core_user_get_users_by_field";

    /// <summary>The courses the student is enrolled in, with their progress (the courses list).</summary>
    public const string UsersCourses = "core_enrol_get_users_courses";

    /// <summary>Courses by id: category name (the study year), contacts (the teaching staff), image, summary.</summary>
    public const string CoursesByField = "core_course_get_courses_by_field";

    /// <summary>A course's sections and activities with their files (the course page, an activity's files).</summary>
    public const string CourseContents = "core_course_get_contents";

    /// <summary>An activity by its course module id: which course and module it is.</summary>
    public const string CourseModule = "core_course_get_course_module";

    /// <summary>The course staff's messaging state: can message, contacts only, online, photo.</summary>
    public const string MemberInfo = "core_message_get_member_info";

    /// <summary>The student's own grades in a course (raw values, ranges, feedback).</summary>
    public const string GradeItems = "gradereport_user_get_grade_items";

    /// <summary>The student's own grade report as Moodle's page shows it, HTML: read for the categories' names only (the headings of
    /// the grades view). <c>core_grades_get_gradeitems</c> has them too, but since MDL-89455 not for students (api#232).</summary>
    public const string GradesTable = "gradereport_user_get_grades_table";

    /// <summary>A page activity's content (pages are HTML the course page opens in place).</summary>
    public const string Pages = "mod_page_get_pages_by_courses";

    /// <summary>Not a web service function: a file's bytes from <c>/webservice/pluginfile.php</c>, with the token. Named
    /// so the usage log and the lists cover it.</summary>
    public const string FileDownload = "webservice_pluginfile";

    /// <summary>Reserves an empty draft area id for an upload or an online text; stores nothing.</summary>
    public const string UnusedDraftItemId = "core_files_get_unused_draft_itemid";

    /// <summary>A course's forums: type, intro, attachment limits, dates, whether Moodle tracks read posts for the student,
    /// their course module ids (a forum's panel, the course's news forum, announcements).</summary>
    public const string ForumsByCourses = "mod_forum_get_forums_by_courses";

    /// <summary>What the student may do in a forum (start discussions, reply, attach, see Q&amp;A replies without
    /// posting).</summary>
    public const string ForumAccess = "mod_forum_get_forum_access_information";

    /// <summary>Whether Moodle takes a new discussion from the student now (single and each-user forums, groups, cut-off),
    /// checked before one is sent.</summary>
    public const string CanAddDiscussion = "mod_forum_can_add_discussion";

    /// <summary>A forum's discussions, a page at a time, with replies and unread counts.</summary>
    public const string ForumDiscussions = "mod_forum_get_forum_discussions";

    /// <summary>A discussion's posts. When Moodle tracks the forum's read posts for the student, it marks the posts it
    /// returns read: opening a discussion marks it read on Campus Virtual, as on the website (Sebastian's decision,
    /// 2026-12-07). Nothing else calls it: a background read would mark posts the student never saw.</summary>
    public const string DiscussionPosts = "mod_forum_get_discussion_posts";

    /// <summary>One post with what the student may do to it (reply, edit, delete), checked before each of those.</summary>
    public const string DiscussionPost = "mod_forum_get_discussion_post";

    /// <summary>The groups the student may post to in a forum with groups. Sent with the course module only: Moodle answers
    /// for the token's own user (<see cref="MoodleClient"/> refuses a <c>userid</c>).</summary>
    public const string ActivityAllowedGroups = "core_group_get_activity_allowed_groups";

    /// <summary>A course's choices with their settings (window, multiple answers, updates, limits, results).</summary>
    public const string ChoicesByCourses = "mod_choice_get_choices_by_courses";

    /// <summary>A choice's options for the student: capacity, answers so far, the student's own, full ones.</summary>
    public const string ChoiceOptions = "mod_choice_get_choice_options";

    /// <summary>A choice's results: the option names of a closed choice (its options call lists none) and the counts the
    /// choice shows. Other students' names in it are never passed on.</summary>
    public const string ChoiceResults = "mod_choice_get_choice_results";

    /// <summary>A group choice's options (the course groups, UPT's lab slots) with capacity and the student's own. Moodle
    /// takes any user id here, so <see cref="MoodleClient"/> sends it only as <c>choicegroupid</c> + <c>userid</c>, the
    /// latter the token's own site user id (another student's choice would show).</summary>
    public const string ChoiceGroupOptions = "mod_choicegroup_get_choicegroup_options";

    /// <summary>The course groups the student is in, of all their courses with one call: their options of the group choices (joining one puts
    /// them in its group). Only the student's own (<see cref="ActingUser"/>: <c>userid</c>).</summary>
    public const string UserGroups = "core_group_get_course_user_groups";

    /// <summary>The comments on the student's own assignment submission (a channel with the teacher). Only for that area:
    /// <see cref="MoodleClient"/> refuses any other component or area.</summary>
    public const string Comments = "core_comment_get_comments";

    /// <summary>The student's conversations, a page at a time (last message, unread, starred, muted, members).</summary>
    public const string Conversations = "core_message_get_conversations";

    /// <summary>One conversation's header (members with their messaging state, starred, muted, can send).</summary>
    public const string Conversation = "core_message_get_conversation";

    /// <summary>A conversation's messages, newest first, a page at a time.</summary>
    public const string ConversationMessages = "core_message_get_conversation_messages";

    /// <summary>The private conversation with one person, if there is one (a person's card links to it).</summary>
    public const string ConversationBetweenUsers = "core_message_get_conversation_between_users";

    /// <summary>Unread conversations by kind (the Messages badge).</summary>
    public const string UnreadConversationCounts = "core_message_get_unread_conversation_counts";

    /// <summary>People who share a course with the student, by name (the new-message picker). Site-wide messaging is off
    /// at UPT, so nobody else comes back.</summary>
    public const string SearchUsers = "core_message_message_search_users";

    /// <summary>The student's contacts.</summary>
    public const string Contacts = "core_message_get_user_contacts";

    /// <summary>Contact requests the student received.</summary>
    public const string ContactRequests = "core_message_get_contact_requests";

    /// <summary>Campus Virtual's own notifications to the student (submission receipts, forum posts, enrolments…), newest
    /// first: the poller turns new ones into the inbox. Only the student's own (<see cref="ActingUser"/>: <c>useridto</c>).</summary>
    public const string PopupNotifications = "message_popup_get_popup_notifications";

    /// <summary>A course's quizzes and their settings (Moodle hides most of them while a quiz is closed).</summary>
    public const string QuizzesByCourses = "mod_quiz_get_quizzes_by_courses";

    /// <summary>A quiz's access rules (the secure window, a password, a time limit), whether the student may attempt it,
    /// and Moodle's reasons why not.</summary>
    public const string QuizAccessInformation = "mod_quiz_get_quiz_access_information";

    /// <summary>The question types a quiz uses: whether the app can show every one of them.</summary>
    public const string QuizRequiredQtypes = "mod_quiz_get_quiz_required_qtypes";

    /// <summary>The student's own attempts at a quiz (<see cref="ActingUser"/>: <c>userid</c>).</summary>
    public const string QuizUserAttempts = "mod_quiz_get_user_attempts";

    /// <summary>The student's own best grade at a quiz, when released (<see cref="ActingUser"/>: <c>userid</c>).</summary>
    public const string QuizBestGrade = "mod_quiz_get_user_best_grade";

    /// <summary>The teacher's overall feedback for a grade.</summary>
    public const string QuizFeedbackForGrade = "mod_quiz_get_quiz_feedback_for_grade";

    /// <summary>Whether a new attempt may start now, and Moodle's reasons why not.</summary>
    public const string QuizAttemptAccessInformation = "mod_quiz_get_attempt_access_information";

    /// <summary>A finished attempt's review, as the quiz's review options allow (never <c>mod_quiz_view_attempt_review</c>,
    /// which logs a view).</summary>
    public const string QuizAttemptReview = "mod_quiz_get_attempt_review";

    /// <summary>A page of the student's own quiz attempt in progress: its questions as Moodle renders them (the API turns them
    /// into typed questions), their sequence checks and the attempt's state and deadline. In a sequential quiz Moodle refuses
    /// any page but the current one. Read before every write to the attempt, and again after it.</summary>
    public const string QuizAttemptData = "mod_quiz_get_attempt_data";

    /// <summary>Every question of the student's own attempt with its state and flag (the question map, and the summary
    /// before finishing). It also answers for an attempt in its grace period, where the pages are closed.</summary>
    public const string QuizAttemptSummary = "mod_quiz_get_attempt_summary";

    /// <summary>A course's feedback activities (mod_feedback) with their settings: anonymous, answered once or many times,
    /// the window (CampusPulse-ro/api#103). Their pages are read with <see cref="FeedbackPageItems"/>: Moodle gives a
    /// student no items once they have submitted (no read-back of answers, as on the website).</summary>
    public const string FeedbacksByCourses = "mod_feedback_get_feedbacks_by_courses";

    /// <summary>Whether the student may answer a feedback activity now (open, not empty, not answered already).</summary>
    public const string FeedbackAccess = "mod_feedback_get_feedback_access_information";

    /// <summary>A feedback activity's page of items, with whether there are pages before and after.</summary>
    public const string FeedbackPageItems = "mod_feedback_get_page_items";

    /// <summary>The student's own answers saved on the feedback's pages and not submitted yet (only their own: it takes no
    /// user).</summary>
    public const string FeedbackUnfinished = "mod_feedback_get_unfinished_responses";

    /// <summary>When the student last submitted a feedback activity (their own only: it takes no user; an anonymous one
    /// answers an error, as it keeps no author).</summary>
    public const string FeedbackLastCompleted = "mod_feedback_get_last_completed";

    /// <summary>A course's databases (mod_data) with their settings: the windows, the entry limits, approval.</summary>
    public const string DatabasesByCourses = "mod_data_get_databases_by_courses";

    /// <summary>Whether the student may add an entry to a database now, and how many entries they have.</summary>
    public const string DatabaseAccess = "mod_data_get_data_access_information";

    /// <summary>A database's fields (type, name, required, options).</summary>
    public const string DatabaseFields = "mod_data_get_fields";

    /// <summary>A database's entries the student may see, a page at a time, with their contents.</summary>
    public const string DatabaseEntries = "mod_data_get_entries";

    /// <summary>One entry, read again after the student added it.</summary>
    public const string DatabaseEntry = "mod_data_get_entry";

    /// <summary>A person's profile in courses the student shares with them (roles, groups, the email when its owner shows
    /// it to course participants).</summary>
    public const string CourseUserProfiles = "core_user_get_course_user_profiles";

    public const string UpdateCompletionManually = "core_completion_update_activity_completion_status_manually";
    public const string SaveSubmission = "mod_assign_save_submission";
    public const string SubmitForGrading = "mod_assign_submit_for_grading";

    /// <summary>A new discussion, after <see cref="CanAddDiscussion"/> said yes and the post fits the forum's limits.</summary>
    public const string AddDiscussion = "mod_forum_add_discussion";

    /// <summary>A reply, after the parent post's own <c>reply</c> capability said yes.</summary>
    public const string AddPost = "mod_forum_add_discussion_post";

    /// <summary>Edits the student's own post, while its <c>edit</c> capability says Moodle allows it (the editing time).</summary>
    public const string UpdatePost = "mod_forum_update_discussion_post";

    /// <summary>Deletes the student's own post (and its discussion with a first post), while its <c>delete</c> capability
    /// says so. Clients confirm it.</summary>
    public const string DeletePost = "mod_forum_delete_post";

    /// <summary>Answers a choice, when it is open and the options are there, not full, as many as it takes.</summary>
    public const string SubmitChoice = "mod_choice_submit_choice_response";

    /// <summary>Withdraws the student's answer to a choice that allows updates, while open.</summary>
    public const string DeleteChoice = "mod_choice_delete_choice_responses";

    /// <summary>Joins a group choice's option: it puts the student in that course group (a lab slot).</summary>
    public const string SubmitChoiceGroup = "mod_choicegroup_submit_choicegroup_response";

    /// <summary>Leaves the student's group choice answer (and that course group), while open.</summary>
    public const string DeleteChoiceGroup = "mod_choicegroup_delete_choicegroup_responses";

    /// <summary>A comment on the student's own submission, when <see cref="Comments"/> says the student may post. Sent
    /// without a confirmation dialog: the Send button names who reads it (Sebastian's chat decision).</summary>
    public const string AddComments = "core_comment_add_comments";

    /// <summary>Starts the student's attempt at a quiz the app may run (no secure window, no Safe Exam Browser, every question
    /// type drawn by the app) when <see cref="QuizAccessInformation"/> says they may start one, with the quiz password when it
    /// has one (a wrong one starts nothing). Clients confirm it first (twice for the last attempt).</summary>
    public const string QuizStartAttempt = "mod_quiz_start_attempt";

    /// <summary>Saves the student's answers in their own attempt in progress (autosave: nothing is graded), after a fresh
    /// read of the questions' pages checked every answer against its question.</summary>
    public const string QuizSaveAttempt = "mod_quiz_save_attempt";

    /// <summary>Submits answers in the student's own attempt: an interactive question's Check and Try again, a sequential
    /// quiz's page before moving on, the attempt's end when the timer runs out, and finishing it (irreversible: only with the
    /// client's explicit confirmation, after its second step).</summary>
    public const string QuizProcessAttempt = "mod_quiz_process_attempt";

    /// <summary>The one <c>*_view_*</c> function allowed: in a sequential quiz it is the only call that moves the attempt to its
    /// next page (the official app calls it on every page change; without it the student could go back). It logs a view of
    /// the attempt. Sent only to move one page forward, from the current page, through
    /// <see cref="MoodleClient.MoveQuizAttemptForwardAsync"/>.</summary>
    public const string QuizViewAttempt = "mod_quiz_view_attempt";

    /// <summary>Flags or unflags a question of the student's own attempt (a marker for themselves), with the checksum Moodle
    /// put in the question's HTML.</summary>
    public const string UpdateQuestionFlag = "core_question_update_flag";

    /// <summary>Saves a page of the student's own answers to a feedback activity and moves on or back; on the last page it
    /// submits them (clients confirm that). Only with its activity, page, direction and the items' own fields
    /// (<see cref="MoodleClient"/> checks them; never a course), after a fresh read of the page checked every answer.</summary>
    public const string FeedbackProcessPage = "mod_feedback_process_page";

    /// <summary>Adds the student's entry to a database, when <see cref="DatabaseAccess"/> says they may, every value checked
    /// against its field first. Only with the database and the fields' values.</summary>
    public const string DatabaseAddEntry = "mod_data_add_entry";

    /// <summary>Deletes the student's own comment, when <see cref="Comments"/> marks it deletable.</summary>
    public const string DeleteComments = "core_comment_delete_comments";

    /// <summary>The first message to a person (it creates the private conversation), when Moodle says the student may
    /// message them. Sent without a confirmation dialog (Sebastian's chat decision); text only, at most 4096 bytes.</summary>
    public const string SendFirstMessage = "core_message_send_instant_messages";

    /// <summary>A message in a conversation the student may write in (<c>cansendmessagetoconversation</c>).</summary>
    public const string SendMessage = "core_message_send_messages_to_conversation";

    /// <summary>Marks a conversation read: opening it does, as on the website (Sebastian's decision).</summary>
    public const string MarkConversationRead = "core_message_mark_all_conversation_messages_as_read";

    /// <summary>Stars a conversation (the student's own list only).</summary>
    public const string StarConversation = "core_message_set_favourite_conversations";

    public const string UnstarConversation = "core_message_unset_favourite_conversations";

    /// <summary>Mutes a conversation's notifications (the student's own only).</summary>
    public const string MuteConversation = "core_message_mute_conversations";

    public const string UnmuteConversation = "core_message_unmute_conversations";

    /// <summary>Deletes a conversation for the student only (the others keep their copy). Clients confirm it twice.</summary>
    public const string DeleteConversation = "core_message_delete_conversations_by_id";

    /// <summary>Asks a person to be a contact (they see the student's name).</summary>
    public const string CreateContactRequest = "core_message_create_contact_request";

    /// <summary>Accepts a contact request the student received.</summary>
    public const string ConfirmContactRequest = "core_message_confirm_contact_request";

    /// <summary>Declines a contact request the student received (the asker isn't told).</summary>
    public const string DeclineContactRequest = "core_message_decline_contact_request";

    /// <summary>Blocks a person from messaging the student, and unblocks them.</summary>
    public const string BlockUser = "core_message_block_user";

    public const string UnblockUser = "core_message_unblock_user";

    /// <summary>A plugin's own mobile app screen (Moodle's "remote add-ons"): the only way a student reaches UPT's questionnaires
    /// (CampusPulse-ro/api#103). It runs any plugin method with any arguments and some of them write, so it is on both lists
    /// but goes out only as one of <see cref="CampusVirtual.MobileContent"/>'s pinned uses, each a read or a write by what it
    /// does (<see cref="MoodleClient"/> checks every call): a questionnaire's start page, a page with the response in progress,
    /// a submitted response, an attendance session's self-marking form (reads); saving a questionnaire page, submitting it,
    /// opening the attendance (a write: Moodle may record an automatic status), marking a session (writes, only from the
    /// student's request with its confirmation, after a fresh read). Never with a <c>userid</c>, nor a teacher's fields.</summary>
    public const string MobileContent = "tool_mobile_get_content";

    /// <summary>Functions that act as a user or answer about one (messaging, groups, the grade table), and the parameter that names them: <see cref="MoodleClient"/> sends
    /// it only as the token's own Moodle user (the session's), so no call can act for, or read the list of, someone
    /// else.</summary>
    public static readonly IReadOnlyDictionary<string, string> ActingUser = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [UserGroups] = "userid",
        [GradesTable] = "userid",
        [Conversations] = "userid",
        [Conversation] = "userid",
        [ConversationMessages] = "currentuserid",
        [ConversationBetweenUsers] = "userid",
        [UnreadConversationCounts] = "userid",
        [SearchUsers] = "userid",
        [Contacts] = "userid",
        [ContactRequests] = "userid",
        [MarkConversationRead] = "userid",
        [StarConversation] = "userid",
        [UnstarConversation] = "userid",
        [MuteConversation] = "userid",
        [UnmuteConversation] = "userid",
        [DeleteConversation] = "userid",
        [CreateContactRequest] = "userid",
        [ConfirmContactRequest] = "requesteduserid",
        [DeclineContactRequest] = "requesteduserid",
        [BlockUser] = "userid",
        [UnblockUser] = "userid",
        [MemberInfo] = "referenceuserid",
        [PopupNotifications] = "useridto",
        [QuizUserAttempts] = "userid",
        [QuizBestGrade] = "userid",
    };

    /// <summary>Not a web service function: Moodle's draft-area upload endpoint (<c>/webservice/upload.php</c>), named
    /// so the usage log and the lists cover it too. It only fills the student's private draft area; nothing is
    /// submitted until <see cref="SaveSubmission"/>, <see cref="AddDiscussion"/> or <see cref="AddPost"/>.</summary>
    public const string DraftUpload = "webservice_upload_draft";

    public static readonly IReadOnlySet<string> Read = new HashSet<string>(StringComparer.Ordinal)
    {
        SiteInfo,
        ActionEvents,
        CompletionStatus,
        CourseOverview,
        Assignments,
        SubmissionStatus,
        UnusedDraftItemId,
        OwnUser,
        UsersCourses,
        CoursesByField,
        CourseContents,
        CourseModule,
        MemberInfo,
        GradeItems,
        GradesTable,
        Pages,
        FileDownload,
        ForumsByCourses,
        ForumAccess,
        CanAddDiscussion,
        ForumDiscussions,
        DiscussionPosts,
        DiscussionPost,
        ActivityAllowedGroups,
        ChoicesByCourses,
        ChoiceOptions,
        ChoiceResults,
        ChoiceGroupOptions,
        UserGroups,
        Comments,
        Conversations,
        Conversation,
        ConversationMessages,
        ConversationBetweenUsers,
        UnreadConversationCounts,
        SearchUsers,
        Contacts,
        ContactRequests,
        CourseUserProfiles,
        PopupNotifications,
        QuizzesByCourses,
        QuizAccessInformation,
        QuizRequiredQtypes,
        QuizUserAttempts,
        QuizBestGrade,
        QuizFeedbackForGrade,
        QuizAttemptAccessInformation,
        QuizAttemptReview,
        QuizAttemptData,
        QuizAttemptSummary,
        MobileContent,
        FeedbacksByCourses,
        FeedbackAccess,
        FeedbackPageItems,
        FeedbackUnfinished,
        FeedbackLastCompleted,
        DatabasesByCourses,
        DatabaseAccess,
        DatabaseFields,
        DatabaseEntries,
        DatabaseEntry,
    };

    /// <summary>
    /// Reads that record something on Campus Virtual for the student, and what (measured on the lab by diffing Moodle's log
    /// before and after each call; CampusPulse-ro/api#112): only the student's own request may make them, never the poller or
    /// the watches (<see cref="MoodleSession.Background"/>; <see cref="MoodleClient"/> refuses them there). Every other read
    /// logs only the web service call itself, as any client's does.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> SideEffectReads = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [SubmissionStatus] = "logs \"feedback viewed\" for the student when it shows them feedback",
        [DiscussionPosts] = "marks the posts it returns read",
        [MobileContent] = "can record an attendance status (a session set to mark the student when the view opens)",
    };

    public static readonly IReadOnlySet<string> Write = new HashSet<string>(StringComparer.Ordinal)
    {
        UpdateCompletionManually,
        SaveSubmission,
        SubmitForGrading,
        DraftUpload,
        AddDiscussion,
        AddPost,
        UpdatePost,
        DeletePost,
        SubmitChoice,
        DeleteChoice,
        SubmitChoiceGroup,
        DeleteChoiceGroup,
        AddComments,
        DeleteComments,
        SendFirstMessage,
        SendMessage,
        MarkConversationRead,
        StarConversation,
        UnstarConversation,
        MuteConversation,
        UnmuteConversation,
        DeleteConversation,
        CreateContactRequest,
        ConfirmContactRequest,
        DeclineContactRequest,
        BlockUser,
        UnblockUser,
        QuizStartAttempt,
        QuizSaveAttempt,
        QuizProcessAttempt,
        QuizViewAttempt,
        UpdateQuestionFlag,
        MobileContent,
        FeedbackProcessPage,
        DatabaseAddEntry,
    };

    /// <summary>True for a function that must never be called, whatever list it ends up on: a mistake in a list must
    /// not open these.</summary>
    public static bool IsNever(string function) => function != QuizViewAttempt && Never().IsMatch(function);

    [GeneratedRegex(@"^(tool_mobile_call_external_functions|tool_mobile_get_autologin_key|core_auth_|auth_|core_user_(update|set|add|agree|remove|delete)|tool_dataprivacy_|tool_policy_)|_view_")]
    private static partial Regex Never();
}
