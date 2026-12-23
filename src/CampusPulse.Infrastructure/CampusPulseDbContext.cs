using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Deadlines;
using CampusPulse.Domain.Push;
using CampusPulse.Domain.Reminders;
using CampusPulse.Domain.Timetable;
using CampusPulse.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace CampusPulse.Infrastructure;

/// <summary>Entities come from CampusPulse.Domain; their mappings go here.</summary>
public sealed class CampusPulseDbContext(DbContextOptions<CampusPulseDbContext> options)
    : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    public DbSet<AccountDeletionCount> AccountDeletionCounts => Set<AccountDeletionCount>();

    public DbSet<UnlinkedIdentity> UnlinkedIdentities => Set<UnlinkedIdentity>();

    public DbSet<PreviousEmail> PreviousEmails => Set<PreviousEmail>();

    public DbSet<UserIdentity> UserIdentities => Set<UserIdentity>();

    public DbSet<EmailSignInCode> EmailSignInCodes => Set<EmailSignInCode>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Deadline> Deadlines => Set<Deadline>();

    public DbSet<PushDevice> PushDevices => Set<PushDevice>();

    public DbSet<PushReceiptPending> PushReceiptsPending => Set<PushReceiptPending>();

    public DbSet<Semester> Semesters => Set<Semester>();

    public DbSet<Programme> Programmes => Set<Programme>();

    public DbSet<StudyGroup> StudyGroups => Set<StudyGroup>();

    public DbSet<Room> Rooms => Set<Room>();

    public DbSet<Subject> Subjects => Set<Subject>();

    public DbSet<TimetableSlot> TimetableSlots => Set<TimetableSlot>();

    public DbSet<OfferedSlot> OfferedSlots => Set<OfferedSlot>();

    public DbSet<TimetableNote> TimetableNotes => Set<TimetableNote>();

    public DbSet<TimetableImportRun> TimetableImportRuns => Set<TimetableImportRun>();

    public DbSet<StudentSettings> StudentSettings => Set<StudentSettings>();

    public DbSet<StudentSemester> StudentSemesters => Set<StudentSemester>();

    public DbSet<StudentSubject> StudentSubjects => Set<StudentSubject>();

    public DbSet<ReminderSettings> ReminderSettings => Set<ReminderSettings>();

    public DbSet<SentClassReminder> SentClassReminders => Set<SentClassReminder>();

    public DbSet<CampusVirtualConnection> CampusVirtualConnections => Set<CampusVirtualConnection>();

    public DbSet<CampusVirtualCourse> CampusVirtualCourses => Set<CampusVirtualCourse>();

    public DbSet<CampusVirtualFile> CampusVirtualFiles => Set<CampusVirtualFile>();

    public DbSet<CampusVirtualDiscussionRead> CampusVirtualDiscussionReads => Set<CampusVirtualDiscussionRead>();

    public DbSet<Notification> Notifications => Set<Notification>();

    public DbSet<NotificationSettings> NotificationSettings => Set<NotificationSettings>();

    public DbSet<CampusVirtualPollState> CampusVirtualPollStates => Set<CampusVirtualPollState>();

    public DbSet<CampusVirtualQuizPassword> CampusVirtualQuizPasswords => Set<CampusVirtualQuizPassword>();

    public DbSet<CampusVirtualWatch> CampusVirtualWatches => Set<CampusVirtualWatch>();

    public DbSet<CampusVirtualAssignmentExtension> CampusVirtualAssignmentExtensions => Set<CampusVirtualAssignmentExtension>();

    public DbSet<CampusVirtualQuestionnaireResponse> CampusVirtualQuestionnaireResponses => Set<CampusVirtualQuestionnaireResponse>();

    public DbSet<DocumentPreview> DocumentPreviews => Set<DocumentPreview>();

    public DbSet<CampusVirtualFileContent> CampusVirtualFileContents => Set<CampusVirtualFileContent>();

    public DbSet<DocumentConversion> DocumentConversions => Set<DocumentConversion>();

    public DbSet<StaffDirectoryEntry> StaffDirectory => Set<StaffDirectoryEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(user =>
        {
            user.ToTable("users");
            user.Property(u => u.Language).HasConversion<string>().HasMaxLength(8);
            user.HasKey(u => u.Id);
            user.Property(u => u.Id).ValueGeneratedNever();
            // The previous release's key (see User): nullable now, unique while set. Identities are the key now.
            user.Property(u => u.EntraObjectId).HasMaxLength(User.EntraObjectIdMaxLength);
            user.HasIndex(u => u.EntraObjectId).IsUnique();
            // The account's verified email, stored normalized (trimmed, lowercase), so unique whatever the case. A new
            // column: users.email stays the previous release's (non-null, not unique, written by it with any token's
            // address), so that release still reads and creates accounts after a rollback.
            user.Property(u => u.Email).HasColumnName("verified_email").HasMaxLength(User.EmailMaxLength);
            user.HasIndex(u => u.Email).IsUnique();
            user.Property(u => u.LegacyEmail).HasColumnName("email").HasMaxLength(User.EmailMaxLength).IsRequired();
            user.Property(u => u.EarlierEmail).HasMaxLength(User.EmailMaxLength);
            user.Property(u => u.DisplayName).HasMaxLength(User.DisplayNameMaxLength).IsRequired();
            // Every table holding a student's data refers to this one with ON DELETE CASCADE, so
            // deleting the row deletes the account (AccountDeletion). A test fails otherwise.
        });

        modelBuilder.Entity<AccountDeletionCount>(count =>
        {
            count.ToTable("account_deletion_counts");
            count.HasKey(c => c.Day);
            count.Property(c => c.Day).ValueGeneratedNever();
        });

        modelBuilder.Entity<PushDevice>(device =>
        {
            device.ToTable("push_devices");
            device.Property(d => d.Language).HasConversion<string>().HasMaxLength(8);
            device.HasKey(d => d.Id);
            device.Property(d => d.Id).ValueGeneratedNever();
            device.HasOne<User>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
            device.Property(d => d.Token).HasMaxLength(PushDevice.TokenMaxLength).IsRequired();
            // One row per app install: a token registered by another student moves to them.
            device.HasIndex(d => d.Token).IsUnique();
            // The per-student device cap drops the least recently registered.
            device.HasIndex(d => new { d.UserId, d.LastRegisteredAt });
            device.HasIndex(d => d.SessionId); // a session that ends takes its device
            device.Property(d => d.Platform).HasMaxLength(10).HasConversion(
                platform => platform == PushPlatform.Ios ? "ios" : "android",
                code => code == "ios" ? PushPlatform.Ios : PushPlatform.Android);
            // text[]; the devices registered before the column existed have none.
            device.Property(d => d.Channels).HasDefaultValueSql("'{}'");
        });

        modelBuilder.Entity<PushReceiptPending>(receipt =>
        {
            receipt.ToTable("push_receipts_pending");
            receipt.HasKey(r => r.TicketId);
            receipt.Property(r => r.TicketId).HasMaxLength(PushReceiptPending.TicketIdMaxLength).ValueGeneratedNever();
            receipt.HasOne<PushDevice>().WithMany().HasForeignKey(r => r.DeviceId).OnDelete(DeleteBehavior.Cascade);
            receipt.HasIndex(r => r.CreatedAt);
        });

        OnTimetableCreating(modelBuilder);
        OnRemindersCreating(modelBuilder);
        OnAccountsCreating(modelBuilder);
        OnCampusVirtualCreating(modelBuilder);
    }

    /// <summary>Campus Virtual (CampusPulse-ro/api#86): a student's encrypted Moodle token, one per account, deleted with
    /// it, or the mark that Campus Virtual refused it. Only ciphertext is stored; the key is a file outside the database
    /// and its backups.</summary>
    private static void OnCampusVirtualCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CampusVirtualConnection>(connection =>
        {
            // A row holds the token (all three columns) or the mark that it was refused, never both and never a part.
            connection.ToTable("campus_virtual_connections", table => table.HasCheckConstraint("ck_campus_virtual_connections_token_or_refused",
                "(ciphertext IS NOT NULL AND nonce IS NOT NULL AND key_version IS NOT NULL AND refused_at IS NULL) OR "
                + "(ciphertext IS NULL AND nonce IS NULL AND key_version IS NULL AND refused_at IS NOT NULL)"));
            connection.HasKey(c => c.UserId);
            connection.HasOne<User>().WithOne().HasForeignKey<CampusVirtualConnection>(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
            // The token's three columns are null once Campus Virtual refused it: the row then only says so (refused_at).
            connection.Ignore(c => c.Token);
            connection.Property(c => c.MoodleUsername).HasMaxLength(CampusVirtualConnection.UsernameMaxLength).IsRequired();
            connection.Property(c => c.MoodleFullName).HasMaxLength(CampusVirtualConnection.FullNameMaxLength).IsRequired();
        });

        // A quiz's password while the student takes it in the app: encrypted, under the connection (disconnecting drops it),
        // until the attempt ends or the row expires.
        modelBuilder.Entity<CampusVirtualQuizPassword>(password =>
        {
            password.ToTable("campus_virtual_quiz_passwords");
            password.HasKey(p => new { p.UserId, p.AttemptId });
            password.Property(p => p.AttemptId).ValueGeneratedNever();
            password.HasOne<CampusVirtualConnection>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            password.Ignore(p => p.Password);
            password.HasIndex(p => p.ExpiresAt);
        });

        // An assignment's extension as the student's own read said it (api#122): under the Campus Virtual connection, so
        // disconnecting drops it.
        modelBuilder.Entity<CampusVirtualAssignmentExtension>(extension =>
        {
            extension.ToTable("campus_virtual_assignment_extensions");
            extension.HasKey(e => new { e.UserId, e.AssignmentId });
            extension.Property(e => e.AssignmentId).ValueGeneratedNever();
            extension.HasOne<CampusVirtualConnection>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
            extension.HasIndex(e => new { e.UserId, e.Cmid });
        });

        // Whether a student's latest response to a questionnaire was sent (api#201): under the Campus Virtual connection too.
        modelBuilder.Entity<CampusVirtualQuestionnaireResponse>(response =>
        {
            response.ToTable("campus_virtual_questionnaire_responses");
            response.HasKey(r => new { r.UserId, r.Cmid });
            response.Property(r => r.Cmid).ValueGeneratedNever();
            response.Property(r => r.State).HasConversion<string>().HasMaxLength(16);
            response.HasOne<CampusVirtualConnection>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
            response.HasIndex(r => r.At); // the yearly cleaning
        });

        // A student's "Remind me" for an opening (api#99): under the Campus Virtual connection, so disconnecting drops it.
        modelBuilder.Entity<CampusVirtualWatch>(watch =>
        {
            watch.ToTable("campus_virtual_watches");
            watch.HasKey(w => new { w.UserId, w.Kind, w.Cmid });
            watch.Property(w => w.Kind).HasConversion<string>().HasMaxLength(16);
            watch.Property(w => w.Cmid).ValueGeneratedNever();
            watch.Property(w => w.CourseName).HasMaxLength(CampusVirtualWatch.NameMaxLength).IsRequired();
            watch.Property(w => w.Name).HasMaxLength(CampusVirtualWatch.NameMaxLength).IsRequired();
            watch.HasOne<CampusVirtualConnection>().WithMany().HasForeignKey(w => w.UserId).OnDelete(DeleteBehavior.Cascade);
            watch.HasIndex(w => w.OpensAt); // the poller's due watches
        });

        // What CampusPulse keeps per student and course: names, visits, re-tags and the structure and grade snapshots
        // (JSON in CampusPulse's own shape), which become history when access ends. Under users, cascading.
        modelBuilder.Entity<CampusVirtualCourse>(course =>
        {
            course.ToTable("campus_virtual_courses");
            course.HasKey(c => new { c.UserId, c.CourseId });
            course.Property(c => c.CourseId).ValueGeneratedNever();
            course.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
            course.Property(c => c.ShortName).HasMaxLength(CampusVirtualCourse.ShortNameMaxLength).IsRequired();
            course.Property(c => c.FullName).HasMaxLength(CampusVirtualCourse.FullNameMaxLength).IsRequired();
            course.Property(c => c.CategoryName).HasMaxLength(CampusVirtualCourse.CategoryMaxLength);
            course.Property(c => c.SectionParts).HasColumnType("jsonb");
            course.Property(c => c.Structure).HasColumnType("jsonb");
            course.Property(c => c.Grades).HasColumnType("jsonb");
        });

        // The files a student's own listings named: the file proxy serves a file only to a student with its row.
        modelBuilder.Entity<CampusVirtualFile>(file =>
        {
            file.ToTable("campus_virtual_files");
            file.HasKey(f => f.Id);
            file.Property(f => f.Id).ValueGeneratedNever();
            file.HasOne<User>().WithMany().HasForeignKey(f => f.UserId).OnDelete(DeleteBehavior.Cascade);
            file.Property(f => f.Url).IsRequired();
            file.Property(f => f.FileName).HasMaxLength(CampusVirtualFile.FileNameMaxLength).IsRequired();
            file.Property(f => f.MimeType).HasMaxLength(CampusVirtualFile.MimeTypeMaxLength);
            file.HasIndex(f => f.UserId);
        });

        modelBuilder.Entity<CampusVirtualDiscussionRead>(read =>
        {
            read.ToTable("campus_virtual_discussion_reads");
            read.HasKey(r => new { r.UserId, r.DiscussionId });
            read.HasOne<User>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Notification>(notification =>
        {
            notification.ToTable("notifications");
            notification.HasKey(n => n.Id);
            notification.Property(n => n.Id).ValueGeneratedNever();
            notification.HasOne<User>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
            notification.Property(n => n.Kind).HasConversion<string>().HasMaxLength(32);
            notification.Property(n => n.SourceKey).HasMaxLength(Notification.SourceKeyMaxLength).IsRequired();
            notification.Property(n => n.Title).HasMaxLength(Notification.TitleMaxLength).IsRequired();
            notification.Property(n => n.Body).HasMaxLength(Notification.BodyMaxLength).IsRequired();
            notification.Property(n => n.Target).HasMaxLength(Notification.TargetMaxLength);
            // Once per thing found, however often the poller sees it.
            notification.HasIndex(n => new { n.UserId, n.SourceKey }).IsUnique();
            notification.HasIndex(n => new { n.UserId, n.CreatedAt });
        });

        modelBuilder.Entity<NotificationSettings>(settings =>
        {
            settings.ToTable("notification_settings");
            settings.HasKey(s => s.UserId);
            settings.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CampusVirtualPollState>(state =>
        {
            state.ToTable("campus_virtual_poll_states");
            state.HasKey(s => s.UserId);
            state.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // The office-file converter (UX spec 04 §4.3): converted PDFs by content hash and the URL → hash map, shared (a student's
        // own file's: under their account, a day; the PDFs are on disk in the converter's cache, in no backup); and the queue of conversions students
        // asked for, under their accounts.
        modelBuilder.Entity<DocumentPreview>(preview =>
        {
            preview.ToTable("document_previews");
            preview.HasKey(p => p.Sha256);
            preview.Property(p => p.Outcome).HasConversion<string>().HasMaxLength(16);
            preview.Property(p => p.Reason).HasMaxLength(DocumentPreview.ReasonMaxLength);
            preview.Property(p => p.ConverterVersion).HasMaxLength(DocumentPreview.VersionMaxLength);
            preview.HasIndex(p => p.LastUsedAt);
            preview.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CampusVirtualFileContent>(content =>
        {
            content.ToTable("campus_virtual_file_contents");
            content.HasKey(c => c.SourceKey);
            content.HasIndex(c => c.Sha256);
        });

        modelBuilder.Entity<DocumentConversion>(conversion =>
        {
            conversion.ToTable("document_conversions");
            conversion.HasKey(c => c.Id);
            conversion.Property(c => c.Id).ValueGeneratedNever();
            conversion.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
            conversion.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);
            conversion.Property(c => c.State).HasConversion<string>().HasMaxLength(16);
            conversion.Property(c => c.SourceName).HasMaxLength(DocumentConversion.NameMaxLength).IsRequired();
            conversion.Property(c => c.Extension).HasMaxLength(DocumentConversion.ExtensionMaxLength).IsRequired();
            conversion.Property(c => c.Reason).HasMaxLength(DocumentConversion.ReasonMaxLength);
            conversion.HasIndex(c => new { c.State, c.RequestedAt });
            conversion.HasIndex(c => c.SourceKey);
            conversion.HasIndex(c => c.UserId);
        });

        // UPT departments' public staff pages (no student's data): read weekly, a source's rows replaced at each refresh.
        modelBuilder.Entity<StaffDirectoryEntry>(entry =>
        {
            entry.ToTable("staff_directory");
            entry.HasKey(e => e.Id);
            entry.Property(e => e.Id).ValueGeneratedNever();
            entry.Property(e => e.Source).HasMaxLength(StaffDirectoryEntry.SourceMaxLength).IsRequired();
            entry.Property(e => e.Name).HasMaxLength(StaffDirectoryEntry.NameMaxLength).IsRequired();
            entry.Property(e => e.NameKey).HasMaxLength(StaffDirectoryEntry.NameMaxLength).IsRequired();
            entry.Property(e => e.Email).HasMaxLength(StaffDirectoryEntry.EmailMaxLength).IsRequired();
            entry.Property(e => e.PageUrl).HasMaxLength(StaffDirectoryEntry.PageUrlMaxLength).IsRequired();
            entry.HasIndex(e => e.NameKey);
            entry.HasIndex(e => e.Source);
        });
    }

    /// <summary>Accounts (CampusPulse-ro/api#63): sign-in methods linked to an account, email sign-in codes, refresh
    /// tokens, and the student's own deadlines. All under <c>users</c> with ON DELETE CASCADE except the codes, which
    /// are per email address (an address may have no account yet); account deletion deletes those itself.</summary>
    private static void OnAccountsCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserIdentity>(identity =>
        {
            identity.ToTable("user_identities");
            // A provider's account belongs to one CampusPulse account; an account has one of each provider.
            identity.HasKey(i => new { i.Provider, i.Subject });
            identity.HasIndex(i => new { i.UserId, i.Provider }).IsUnique();
            identity.HasIndex(i => i.Email);
            identity.Property(i => i.Provider).HasMaxLength(UserIdentity.ProviderMaxLength);
            identity.Property(i => i.Subject).HasMaxLength(UserIdentity.SubjectMaxLength);
            identity.Property(i => i.Email).HasMaxLength(User.EmailMaxLength);
            identity.HasOne<User>().WithMany().HasForeignKey(i => i.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UnlinkedIdentity>(unlinked =>
        {
            unlinked.ToTable("unlinked_identities");
            // One row per provider account and account it was unlinked from; a sign-in looks them up by the former.
            unlinked.HasKey(u => new { u.Provider, u.Subject, u.UserId });
            unlinked.Property(u => u.Provider).HasMaxLength(UserIdentity.ProviderMaxLength);
            unlinked.Property(u => u.Subject).HasMaxLength(UserIdentity.SubjectMaxLength);
            unlinked.HasOne<User>().WithMany().HasForeignKey(u => u.UserId).OnDelete(DeleteBehavior.Cascade);
            unlinked.HasIndex(u => u.UserId);
        });

        modelBuilder.Entity<PreviousEmail>(previous =>
        {
            previous.ToTable("previous_emails");
            // One row per account and address it moved away from; a sign-in looks them up by the address.
            previous.HasKey(p => new { p.UserId, p.Email });
            previous.Property(p => p.Email).HasMaxLength(User.EmailMaxLength);
            previous.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            previous.HasIndex(p => p.Email);
        });

        modelBuilder.Entity<EmailSignInCode>(code =>
        {
            code.ToTable("email_sign_in_codes");
            code.HasKey(c => c.Email);
            code.Property(c => c.Email).HasMaxLength(User.EmailMaxLength);
            code.Property(c => c.CodeHash).HasMaxLength(32);
            code.Property(c => c.Salt).HasMaxLength(16);
            code.Property(c => c.SendNetworks).HasDefaultValueSql("'{}'");
            code.Property(c => c.AttemptNetworks).HasDefaultValueSql("'{}'");
            // The cleanup deletes rows a day after their last code.
            code.HasIndex(c => c.CreatedAt);
        });

        modelBuilder.Entity<RefreshToken>(token =>
        {
            token.ToTable("refresh_tokens");
            token.HasKey(t => t.TokenHash);
            token.Property(t => t.TokenHash).HasMaxLength(64).IsFixedLength();
            token.Property(t => t.ReplacedByHash).HasMaxLength(64).IsFixedLength();
            token.Property(t => t.Method).HasMaxLength(RefreshToken.MethodMaxLength).IsRequired();
            token.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            // Reuse revokes a family; the cleanup deletes expired tokens.
            token.HasIndex(t => t.FamilyId);
            token.HasIndex(t => t.ExpiresAt);
        });

        modelBuilder.Entity<Deadline>(deadline =>
        {
            deadline.ToTable("deadlines");
            deadline.HasKey(d => d.Id);
            deadline.Property(d => d.Id).ValueGeneratedNever();
            deadline.Property(d => d.Title).HasMaxLength(Deadline.TitleMaxLength).IsRequired();
            deadline.Property(d => d.Course).HasMaxLength(Deadline.CourseMaxLength);
            deadline.Property(d => d.Notes).HasMaxLength(Deadline.NotesMaxLength);
            deadline.HasOne<User>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
            deadline.HasIndex(d => new { d.UserId, d.DueAt });
        });
    }

    /// <summary>Class reminders (CampusPulse-ro/api#53): the student's lead, and the reminders already sent
    /// (so none goes out twice). Both are the student's, deleted with the account.</summary>
    private static void OnRemindersCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ReminderSettings>(settings =>
        {
            settings.ToTable("reminder_settings");
            settings.HasKey(s => s.UserId);
            settings.HasOne<User>().WithOne().HasForeignKey<ReminderSettings>(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SentClassReminder>(sent =>
        {
            sent.ToTable("class_reminders_sent");
            sent.HasKey(s => new { s.UserId, s.Date, s.StartsAt, s.SubjectId });
            sent.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            // No key to subjects: a row only has to outlive the class by a little, and the sender deletes it
            // after two days by this index.
            sent.HasIndex(s => s.SentAt);
        });
    }

    /// <summary>
    /// The timetable (CampusPulse-ro/api#5): what the import writes (semesters, programmes, study
    /// groups, rooms, subjects, slots, offers, notes, import runs) and what students own (their group
    /// and their optional subjects, both deleted with the account).
    /// </summary>
    private static void OnTimetableCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Semester>(semester =>
        {
            semester.ToTable("semesters");
            semester.HasKey(s => s.Id);
            semester.Property(s => s.Id).ValueGeneratedNever();
            semester.Property(s => s.AcademicYear).HasMaxLength(Semester.AcademicYearMaxLength).IsRequired();
            semester.HasIndex(s => new { s.AcademicYear, s.Number }).IsUnique();
            semester.HasMany(s => s.Weeks).WithOne().HasForeignKey(w => w.SemesterId).OnDelete(DeleteBehavior.Cascade);
            semester.HasMany(s => s.NonTeachingDays).WithOne().HasForeignKey(d => d.SemesterId).OnDelete(DeleteBehavior.Cascade);
            semester.HasMany(s => s.Breaks).WithOne().HasForeignKey(b => b.SemesterId).OnDelete(DeleteBehavior.Cascade);
            semester.Ignore(s => s.WeekCount);
            semester.Ignore(s => s.FirstDay);
            semester.Ignore(s => s.LastDay);
        });

        modelBuilder.Entity<TeachingWeek>(week =>
        {
            week.ToTable("teaching_weeks");
            week.HasKey(w => new { w.SemesterId, w.Number });
        });

        modelBuilder.Entity<NonTeachingDay>(day =>
        {
            day.ToTable("non_teaching_days");
            day.HasKey(d => new { d.SemesterId, d.Date });
            day.Property(d => d.ReasonRo).HasMaxLength(CalendarName.MaxLength).IsRequired();
            day.Property(d => d.ReasonEn).HasMaxLength(CalendarName.MaxLength);
            day.Ignore(d => d.Reason);
        });

        modelBuilder.Entity<SemesterBreak>(semesterBreak =>
        {
            semesterBreak.ToTable("semester_breaks");
            semesterBreak.HasKey(b => new { b.SemesterId, b.From });
            semesterBreak.Property(b => b.NameRo).HasMaxLength(CalendarName.MaxLength);
            semesterBreak.Property(b => b.NameEn).HasMaxLength(CalendarName.MaxLength);
            semesterBreak.Ignore(b => b.Name);
        });

        modelBuilder.Entity<Programme>(programme =>
        {
            programme.ToTable("programmes");
            programme.HasKey(p => p.Id);
            programme.Property(p => p.Id).ValueGeneratedNever();
            programme.Property(p => p.Code).HasMaxLength(Programme.CodeMaxLength).IsRequired();
            programme.HasIndex(p => p.Code).IsUnique();
            programme.Property(p => p.Name).HasMaxLength(Programme.NameMaxLength).IsRequired();
        });

        modelBuilder.Entity<StudyGroup>(group =>
        {
            group.ToTable("study_groups");
            group.HasKey(g => g.Id);
            group.Property(g => g.Id).ValueGeneratedNever();
            group.HasOne<Semester>().WithMany().HasForeignKey(g => g.SemesterId).OnDelete(DeleteBehavior.Cascade);
            group.HasOne<Programme>().WithMany().HasForeignKey(g => g.ProgrammeId).OnDelete(DeleteBehavior.Restrict);
            group.Property(g => g.Series).HasMaxLength(StudyGroup.SeriesMaxLength).IsRequired();
            // "group" is an SQL keyword.
            group.Property(g => g.Group).HasColumnName("group_number");
            group.Property(g => g.Source).HasMaxLength(200).IsRequired();
            group.HasIndex(g => new { g.SemesterId, g.ProgrammeId, g.Year, g.Series, g.Group, g.Subgroup }).IsUnique();
            group.Ignore(g => g.Label);
        });

        modelBuilder.Entity<Room>(room =>
        {
            room.ToTable("rooms");
            room.HasKey(r => r.Id);
            room.Property(r => r.Id).ValueGeneratedNever();
            room.Property(r => r.Code).HasMaxLength(Room.CodeMaxLength).IsRequired();
            room.HasIndex(r => r.Code).IsUnique();
            room.Property(r => r.Building).HasMaxLength(100);
            room.Property(r => r.Floor).HasMaxLength(20);
        });

        modelBuilder.Entity<Subject>(subject =>
        {
            subject.ToTable("subjects");
            subject.HasKey(s => s.Id);
            subject.Property(s => s.Id).ValueGeneratedNever();
            subject.HasOne<Semester>().WithMany().HasForeignKey(s => s.SemesterId).OnDelete(DeleteBehavior.Cascade);
            subject.HasOne<Programme>().WithMany().HasForeignKey(s => s.ProgrammeId).OnDelete(DeleteBehavior.Restrict);
            subject.Property(s => s.Name).HasMaxLength(Subject.NameMaxLength).IsRequired();
            subject.Property(s => s.ShortName).HasMaxLength(Subject.ShortNameMaxLength);
            subject.Property(s => s.Choice).HasConversion<string>().HasMaxLength(10);
            subject.Property(s => s.Source).HasMaxLength(200).IsRequired();
            subject.HasIndex(s => new { s.SemesterId, s.ProgrammeId, s.Year, s.Name }).IsUnique();
        });

        modelBuilder.Entity<TimetableSlot>(slot =>
        {
            slot.ToTable("timetable_slots");
            slot.HasKey(s => s.Id);
            slot.Property(s => s.Id).ValueGeneratedNever();
            slot.HasOne<Semester>().WithMany().HasForeignKey(s => s.SemesterId).OnDelete(DeleteBehavior.Cascade);
            slot.HasOne<Subject>().WithMany().HasForeignKey(s => s.SubjectId).OnDelete(DeleteBehavior.Cascade);
            slot.HasOne<Room>().WithMany().HasForeignKey(s => s.RoomId).OnDelete(DeleteBehavior.SetNull);
            slot.Property(s => s.Weeks).HasConversion(w => w.Mask, mask => new WeekSet(mask));
            slot.Property(s => s.Teacher).HasMaxLength(TimetableSlot.TeacherMaxLength);
            slot.Property(s => s.Note).HasMaxLength(TimetableSlot.NoteMaxLength);
            slot.Property(s => s.Source).HasMaxLength(200).IsRequired();
            slot.Property(s => s.SourceCell).HasMaxLength(TimetableSlot.SourceCellMaxLength).IsRequired();
            slot.Property(s => s.RawText).HasMaxLength(TimetableSlot.RawTextMaxLength).IsRequired();
            slot.HasMany(s => s.Groups).WithOne().HasForeignKey(g => g.SlotId).OnDelete(DeleteBehavior.Cascade);
            // A re-import replaces one workbook's slots; the room view reads a room's.
            slot.HasIndex(s => new { s.SemesterId, s.Source });
            slot.HasIndex(s => s.RoomId);
        });

        modelBuilder.Entity<TimetableSlotGroup>(link =>
        {
            link.ToTable("timetable_slot_groups");
            link.HasKey(l => new { l.SlotId, l.StudyGroupId });
            link.HasOne<StudyGroup>().WithMany().HasForeignKey(l => l.StudyGroupId).OnDelete(DeleteBehavior.Cascade);
            link.HasIndex(l => l.StudyGroupId);
        });

        modelBuilder.Entity<OfferedSlot>(offer =>
        {
            offer.ToTable("offered_slots");
            offer.HasKey(o => o.Id);
            offer.Property(o => o.Id).ValueGeneratedNever();
            offer.HasOne<Subject>().WithMany().HasForeignKey(o => o.SubjectId).OnDelete(DeleteBehavior.Cascade);
            offer.HasOne<Room>().WithMany().HasForeignKey(o => o.RoomId).OnDelete(DeleteBehavior.SetNull);
            offer.Property(o => o.Weeks).HasConversion(w => w.Mask, mask => new WeekSet(mask));
            offer.Property(o => o.SourceCell).HasMaxLength(TimetableSlot.SourceCellMaxLength).IsRequired();
            offer.Property(o => o.RawText).HasMaxLength(TimetableSlot.RawTextMaxLength).IsRequired();
            offer.HasIndex(o => o.SubjectId);
            offer.HasIndex(o => o.RoomId);
        });

        modelBuilder.Entity<TimetableNote>(note =>
        {
            note.ToTable("timetable_notes");
            note.HasKey(n => n.Id);
            note.Property(n => n.Id).ValueGeneratedNever();
            note.HasOne<Semester>().WithMany().HasForeignKey(n => n.SemesterId).OnDelete(DeleteBehavior.Cascade);
            note.HasOne<Programme>().WithMany().HasForeignKey(n => n.ProgrammeId).OnDelete(DeleteBehavior.Restrict);
            note.Property(n => n.Text).HasMaxLength(TimetableNote.TextMaxLength).IsRequired();
            note.Property(n => n.Source).HasMaxLength(200).IsRequired();
            note.Property(n => n.SourceCell).HasMaxLength(TimetableSlot.SourceCellMaxLength).IsRequired();
            note.HasIndex(n => new { n.SemesterId, n.ProgrammeId, n.Year });
        });

        modelBuilder.Entity<TimetableImportRun>(run =>
        {
            run.ToTable("timetable_import_runs");
            run.HasKey(r => r.Id);
            run.Property(r => r.Id).ValueGeneratedNever();
            run.HasOne<Semester>().WithMany().HasForeignKey(r => r.SemesterId).OnDelete(DeleteBehavior.Cascade);
            run.Property(r => r.Source).HasMaxLength(200).IsRequired();
            run.Property(r => r.FileName).HasMaxLength(200).IsRequired();
            run.Property(r => r.FileSha256).HasMaxLength(64).IsFixedLength().IsRequired();
            run.Property(r => r.OverridesSha256).HasMaxLength(64).IsFixedLength().IsRequired();
            run.Property(r => r.Summary).IsRequired();
            run.HasIndex(r => new { r.SemesterId, r.Source, r.ImportedAt });
            // The timetable cache's version: the newest run (ORDER BY imported_at DESC, id DESC LIMIT 1), read every
            // few seconds by every API instance; read backwards, this index answers it with one entry.
            run.HasIndex(r => new { r.ImportedAt, r.Id });
        });

        modelBuilder.Entity<StudentSettings>(settings =>
        {
            settings.ToTable("student_settings");
            settings.HasKey(s => s.UserId);
            settings.HasOne<User>().WithOne().HasForeignKey<StudentSettings>(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            // Not under users. The import retires groups instead of deleting them; if a group row is ever
            // deleted, the student's choice is cleared, not their settings.
            settings.HasOne<StudyGroup>().WithMany().HasForeignKey(s => s.StudyGroupId).OnDelete(DeleteBehavior.SetNull);
            settings.HasIndex(s => s.StudyGroupId);
        });

        modelBuilder.Entity<StudentSemester>(semester =>
        {
            semester.ToTable("student_semesters");
            semester.HasKey(s => new { s.UserId, s.SemesterId });
            semester.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            semester.HasOne<Semester>().WithMany().HasForeignKey(s => s.SemesterId).OnDelete(DeleteBehavior.Cascade);
            semester.HasOne<StudyGroup>().WithMany().HasForeignKey(s => s.StudyGroupId).OnDelete(DeleteBehavior.SetNull);
            semester.HasIndex(s => s.SemesterId);
            semester.HasIndex(s => s.StudyGroupId);
        });

        modelBuilder.Entity<StudentSubject>(choice =>
        {
            choice.ToTable("student_subjects");
            choice.HasKey(c => new { c.UserId, c.SubjectId });
            choice.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
            // The import never deletes a subject (it retires it), so a choice outlives its subject's
            // disappearance from the faculty's files; this only matters if a subject row is ever deleted.
            choice.HasOne<Subject>().WithMany().HasForeignKey(c => c.SubjectId).OnDelete(DeleteBehavior.Cascade);
            choice.HasOne<OfferedSlot>().WithMany().HasForeignKey(c => c.OfferedSlotId).OnDelete(DeleteBehavior.SetNull);
            choice.HasIndex(c => c.SubjectId);
            choice.HasIndex(c => c.OfferedSlotId);
        });
    }
}
