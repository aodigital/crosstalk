// Step-by-step instructions shown inside the setup wizard. Plain data: app.js renders it.
// Keep these in sync with what the Twitch and Google consoles actually look like, and bump
// `verified` whenever they are re-checked. Images live in guides/img/ (see the README there).
window.GUIDES = {
  verified: '8 December 2026',
  reportUrl: 'https://github.com/aodigital/crosstalk/issues/new?title=Wizard%20instructions%20out%20of%20date',

  twitch: {
    label: 'Twitch',
    estimate: 'about 5 minutes',
    steps: [
      {
        id: 'twitch-app',
        title: 'Register a Twitch application',
        time: '3 min',
        image: 'twitch-register.png',
        form: 'twitchApp',
        intro: 'Crosstalk talks to Twitch as an application that you own. Registering one is free and takes a couple of minutes.',
        steps: [
          'Open the <strong>Twitch Developer Console</strong> with the button below and sign in with the Twitch account that will <em>post</em> the relayed messages. For most streamers that is your own channel account. (A separate bot account will be supported in a later version.)',
          'Twitch requires <strong>two-factor authentication</strong> on any account that registers an application. If you are prompted to turn it on, do that first and come back.',
          'Click <strong>Register Your Application</strong> (the button below opens that form directly).',
          '<strong>Name:</strong> anything that is not already taken on Twitch, for example <code>Crosstalk for YOURCHANNEL</code>. Twitch rejects names that contain the word "Twitch".',
          '<strong>OAuth Redirect URLs:</strong> type <code>http://localhost</code> and click <strong>Add</strong>. Twitch insists on at least one even though Crosstalk signs in with a code and never uses it.',
          '<strong>Category:</strong> Chat Bot.',
          '<strong>Client Type:</strong> <strong>Public</strong>. This one matters. Crosstalk can only stay signed in on a Public client. If it is left on Confidential, the login will stop working after a few hours.',
          'Solve the captcha and click <strong>Create</strong>.',
          'Back on the Applications list, click <strong>Manage</strong> next to your new application and copy the <strong>Client ID</strong>. You do <em>not</em> need a client secret, so do not generate one.',
          'Paste the Client ID below and click Save.',
        ],
        links: [
          { label: 'Open: Register Your Application', url: 'https://dev.twitch.tv/console/apps/create' },
          { label: 'Open: your Twitch applications', url: 'https://dev.twitch.tv/console/apps' },
        ],
      },
      {
        id: 'twitch-auth',
        title: 'Authorize Crosstalk on Twitch',
        time: '1 min',
        image: 'twitch-activate.png',
        form: 'twitchAuth',
        intro: 'This links the application you just registered to your Twitch account so Crosstalk can read and post in your chat.',
        steps: [
          'Click <strong>Start</strong> below. Crosstalk will show an 8-character code and open <code>twitch.tv/activate</code> in a new tab.',
          'Make sure you are signed in to Twitch as the account that should post the relayed messages, then type the code and click <strong>Activate</strong>.',
          'Twitch will list the permissions Crosstalk is asking for: <em>read chat messages</em>, <em>send chat messages</em>, and <em>act as a bot in your channel</em>. Click <strong>Authorize</strong>.',
          'Come back to this page. Crosstalk notices the approval on its own, usually within a few seconds.',
        ],
        links: [],
      },
      {
        id: 'twitch-check',
        title: 'Check Twitch works',
        time: '10 sec',
        form: 'twitchTest',
        intro: 'A quick round-trip to make sure Twitch accepts the login and granted every permission Crosstalk needs.',
        steps: [
          'Click <strong>Check</strong>. Crosstalk asks Twitch who you are signed in as and which permissions were granted.',
          'If a permission is listed as missing, go back one step and authorize again. That usually happens when an older authorization was approved before a permission was added.',
        ],
        links: [],
      },
    ],
  },

  youtube: {
    label: 'YouTube',
    estimate: 'about 15 minutes',
    steps: [
      {
        id: 'yt-project',
        title: 'Create a Google Cloud project',
        time: '3 min',
        image: 'google-new-project.png',
        form: 'ack',
        intro: 'YouTube\'s API lives behind Google Cloud. A project is just a container for the API access and its daily quota. It is free and needs no credit card.',
        steps: [
          'Decide which Google account to use. It must be an <strong>owner or manager of the YouTube channel</strong>, meaning the account you sign in to YouTube Studio with. If your channel is a Brand Account, use the Google account that manages it; you will pick the channel itself at the sign-in step.',
          'Open <strong>New Project</strong> with the button below. The first time you use Google Cloud it asks you to pick a country and agree to its terms. There is no billing step.',
          '<strong>Project name:</strong> <code>Crosstalk</code> (or anything you like). <strong>Location:</strong> leave as <em>No organisation</em>. Click <strong>Create</strong> and wait for the notification that it finished, usually under a minute.',
          'Check the <strong>project picker</strong> at the top of the page now shows <em>Crosstalk</em>. Every following step applies to whichever project is selected there, so this is the most common thing to get wrong.',
          'If you see <em>"You don\'t have permission to create a project"</em>, the Google account belongs to a Workspace organisation whose admin has disabled it. Use a personal Google account instead, and add it as a manager of the channel in YouTube Studio under Settings → Permissions.',
        ],
        links: [
          { label: 'Open: New Project', url: 'https://console.cloud.google.com/projectcreate' },
        ],
      },
      {
        id: 'yt-enable',
        title: 'Enable the YouTube Data API',
        time: '1 min',
        image: 'google-enable-api.png',
        form: 'ack',
        intro: 'The project exists but cannot talk to YouTube until this API is switched on for it.',
        steps: [
          'Open the <strong>YouTube Data API v3</strong> library page with the button below.',
          'Confirm the project picker at the top still says <em>Crosstalk</em>.',
          'Click <strong>Enable</strong>. When the page changes to show <em>API enabled</em> or a <em>Manage</em> button, you are done.',
        ],
        links: [
          { label: 'Open: YouTube Data API v3', url: 'https://console.cloud.google.com/apis/library/youtube.googleapis.com' },
        ],
      },
      {
        id: 'yt-consent',
        title: 'Set up the sign-in screen and publish it',
        time: '4 min',
        image: 'google-publish.png',
        form: 'ack',
        intro: 'Google needs a name to show on the sign-in screen, and the screen has to be "published" so your login does not expire every week. Google calls this area <strong>Google Auth Platform</strong>; older guides call it the <em>OAuth consent screen</em>. Same thing.',
        steps: [
          'Open <strong>Google Auth Platform</strong> with the button below and click <strong>Get started</strong>.',
          '<strong>App information:</strong> App name <code>Crosstalk</code>, User support email: your own address. Next.',
          '<strong>Audience:</strong> <strong>External</strong>. Next. (<em>Internal</em> only exists for Workspace organisations.)',
          '<strong>Contact information:</strong> your email again. Next. Agree to the policy, then <strong>Create</strong>.',
          'Now open the <strong>Audience</strong> page (second button) and click <strong>Publish app</strong>, then confirm. The publishing status should change to <em>In production</em>.',
          'Why publish? While the app is in <em>Testing</em>, Google signs it out every 7 days. Published, the login stays valid until you revoke it.',
          'Because the app is <em>unverified</em>, Google will show a warning when you sign in. That is expected: you are the only user and it is your own project. You do <strong>not</strong> need to submit it for verification, add a logo, or write a privacy policy.',
          'Do not add any scopes on these pages. Crosstalk asks for exactly what it needs when you sign in.',
        ],
        links: [
          { label: 'Open: Google Auth Platform', url: 'https://console.cloud.google.com/auth/overview' },
          { label: 'Open: Audience (Publish app)', url: 'https://console.cloud.google.com/auth/audience' },
        ],
      },
      {
        id: 'yt-client',
        title: 'Create an OAuth client and paste its keys',
        time: '2 min',
        image: 'google-client-created.png',
        form: 'youtubeApp',
        intro: 'This produces the two values Crosstalk needs: a Client ID and a Client secret. They identify your project, not your account.',
        steps: [
          'Open <strong>Clients</strong> with the button below and click <strong>Create client</strong>. (If you land on the older Credentials page instead: <em>Create credentials → OAuth client ID</em>.)',
          '<strong>Application type:</strong> <strong>Desktop app</strong>. <strong>Name:</strong> <code>Crosstalk Desktop</code>. Click <strong>Create</strong>.',
          'A dialog shows the <strong>Client ID</strong> (it ends in <code>.apps.googleusercontent.com</code>) and the <strong>Client secret</strong>. Copy both into the fields below.',
          'Copy the secret <em>now</em>. Google may not show it again after you close the dialog. If you lose it, delete the client and create another; nothing else is affected.',
          'Desktop clients do not need a redirect URI, so there is nothing else to fill in.',
        ],
        links: [
          { label: 'Open: Clients', url: 'https://console.cloud.google.com/auth/clients' },
          { label: 'Open: Credentials (older page)', url: 'https://console.cloud.google.com/apis/credentials' },
        ],
      },
      {
        id: 'yt-auth',
        title: 'Sign in with Google',
        time: '1 min',
        image: 'google-unverified.png',
        form: 'youtubeAuth',
        intro: 'Links your project to your channel. Crosstalk will be able to read your live chat, post messages to it, and find your active broadcast. Nothing else.',
        steps: [
          'Click <strong>Sign in with Google</strong> below. A Google page opens in a new tab.',
          'Choose the Google account from step 1. If it manages more than one channel, Google asks which one; pick the channel you stream on.',
          'You will see <em>"Google hasn\'t verified this app"</em>. Click <strong>Advanced</strong>, then <strong>Go to Crosstalk (unsafe)</strong>. This is the expected warning for a personal, unverified project.',
          'Tick the box for managing your YouTube account and click <strong>Continue</strong>.',
          'The tab turns into a Crosstalk page saying <em>Done</em>. Close it and come back here.',
          'You can revoke this at any time from your Google account\'s third-party access page.',
        ],
        links: [
          { label: 'Google account: third-party access', url: 'https://myaccount.google.com/connections' },
        ],
      },
      {
        id: 'yt-check',
        title: 'Check YouTube works',
        time: '10 sec',
        form: 'youtubeTest',
        intro: 'One cheap call (1 quota unit out of 10,000) to confirm the project, API and sign-in all line up.',
        steps: [
          'Click <strong>Check</strong>. Crosstalk asks YouTube which channel is signed in.',
          'If it says the API is not enabled, go back to step 2 and make sure the right project was selected. If it says permission was not granted, sign in again and tick the YouTube box.',
        ],
        links: [],
      },
    ],
  },
};
