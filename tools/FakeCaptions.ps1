# Fake "Teams live captions" window for testing Caption Bridge without a real meeting.
#
# It behaves like Teams: words appear one at a time, a word gets corrected mid-line,
# punctuation is added when the sentence ends, consecutive lines from the same person
# omit the name, and old lines scroll out. Caption Bridge finds it because the caption
# panel is named "Live Captions" (the default selector) and the window belongs to powershell.exe.
#
#   powershell -ExecutionPolicy Bypass -File tools\FakeCaptions.ps1            # loops forever
#   powershell -ExecutionPolicy Bypass -File tools\FakeCaptions.ps1 -Once -WordMs 150
param(
    [int]$WordMs = 220,      # delay between words
    [int]$PauseMs = 1500,    # silence after some sentences (tests the quiet-time rule)
    [switch]$Once            # stop after one pass of the script
)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

# Speaker, text, pause-after (true = silence, false = next line follows at once: tests the newer-line rule),
# optional "wrong|right" word that is shown wrong first and corrected while speaking.
$script:setA = @(
    @("Alice Nguyen", "Good morning everyone, let's start the daily stand-up.", $true, ""),
    @("Bob Tran", "Yesterday I finished the Azure DevOps pipeline for the mobile app.", $false, "pipe|pipeline"),
    @("Bob Tran", "Today I'm going to fix the login bug that QA reported.", $true, "bag|bug"),
    @("Alice Nguyen", "Great. What is the deadline for the release?", $false, ""),
    @("Chi Le", "We planned to ship on Friday, but there's a risk with the payment integration.", $true, "their|there's"),
    @("Alice Nguyen", "Okay, can you write down the risks in Jira after this meeting?", $true, ""),
    @("Chi Le", "Sure, I'll do it right after the call.", $true, ""),
    @("Bob Tran", "One more thing: the staging server will be down tonight for maintenance.", $true, ""),
    @("Alice Nguyen", "Thanks everyone, see you tomorrow.", $true, "")
)
# A second meeting, so looping does not repeat the same lines within Caption Bridge's 30 s duplicate window.
$script:setB = @(
    @("Minh Pham", "Let's review the customer feedback from last week.", $true, ""),
    @("Lan Vo", "Most users like the new dashboard, but they say it loads slowly.", $false, ""),
    @("Lan Vo", "About forty percent of the complaints are about the export feature.", $true, ""),
    @("Minh Pham", "Can we add caching to make the dashboard faster?", $false, "cashing|caching"),
    @("Huy Dang", "Yes, I can try Redis this sprint and share the results on Thursday.", $true, ""),
    @("Minh Pham", "Perfect. Please keep the API backward compatible.", $true, ""),
    @("Lan Vo", "I will update the documentation in Confluence.", $true, ""),
    @("Minh Pham", "Great work, everyone. Let's wrap up here.", $true, "")
)
$script:round = 0
$script:lines = $script:setA

$form = New-Object System.Windows.Forms.Form
$form.Text = "Fake Teams meeting (Caption Bridge simulator)"
$form.Width = 760; $form.Height = 330
$form.BackColor = [System.Drawing.Color]::FromArgb(36, 36, 36)
$form.StartPosition = "Manual"; $form.Left = 60; $form.Top = 60

$panel = New-Object System.Windows.Forms.FlowLayoutPanel
$panel.Dock = "Fill"; $panel.FlowDirection = "TopDown"; $panel.WrapContents = $false
$panel.Padding = New-Object System.Windows.Forms.Padding(10)
$panel.AccessibleName = "Live Captions"
$form.Controls.Add($panel)

$white = [System.Drawing.Color]::White
$blue = [System.Drawing.Color]::FromArgb(140, 203, 255)

function New-CaptionItem([string]$speaker) {
    $item = New-Object System.Windows.Forms.Panel
    $item.Width = 710; $item.Height = 52; $item.Margin = New-Object System.Windows.Forms.Padding(0, 0, 0, 6)
    $y = 0
    if ($speaker) {
        $name = New-Object System.Windows.Forms.Label
        $name.Text = $speaker; $name.ForeColor = $blue; $name.AutoSize = $true; $name.Top = 0
        $name.Font = New-Object System.Drawing.Font("Segoe UI", 9, [System.Drawing.FontStyle]::Bold)
        $item.Controls.Add($name); $y = 20
    } else { $item.Height = 32 }
    $text = New-Object System.Windows.Forms.Label
    $text.ForeColor = $white; $text.Top = $y; $text.Width = 700; $text.Height = 28
    $text.Font = New-Object System.Drawing.Font("Segoe UI", 11)
    $item.Controls.Add($text)
    $panel.Controls.Add($item)
    while ($panel.Controls.Count -gt 4) { $panel.Controls.RemoveAt(0) }   # old lines scroll out
    return $text
}

# State machine driven by a UI timer.
$script:li = 0; $script:wi = 0; $script:label = $null; $script:words = @()
$script:lastSpeaker = ""; $script:waitUntil = [DateTime]::MinValue; $script:fixAt = -1

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = $WordMs
$timer.Add_Tick({
    if ([DateTime]::Now -lt $script:waitUntil) { return }
    if ($script:li -ge $script:lines.Count) {
        if ($Once) { $timer.Stop(); return }
        $script:round++
        $script:lines = if ($script:round % 2 -eq 0) { $script:setA } else { $script:setB }
        $script:li = 0; $script:lastSpeaker = ""
        $script:waitUntil = [DateTime]::Now.AddSeconds(3)
        return
    }
    $line = $script:lines[$script:li]
    $speaker, $sentence, $pauseAfter, $fix = $line

    if ($script:label -eq $null) {
        # New line. Teams omits the name for consecutive lines from the same speaker.
        $shown = if ($speaker -eq $script:lastSpeaker) { "" } else { $speaker }
        $script:label = New-CaptionItem $shown
        $script:lastSpeaker = $speaker
        # Teams shows lowercase, unpunctuated words while speaking.
        $script:words = ($sentence.TrimEnd('.', '?', '!') -replace ',', '').ToLower().Split(' ')
        $script:wi = 0
        $script:fixAt = -1
        if ($fix) {
            $wrong, $right = $fix.Split('|')
            $idx = [Array]::IndexOf($script:words, $right.ToLower())
            if ($idx -ge 0) { $script:words[$idx] = $wrong; $script:fixAt = $idx; $script:fixWord = $right.ToLower() }
        }
    }

    if ($script:wi -lt $script:words.Count) {
        $script:wi++
        # Correct the misheard word two words later, like the recognizer does.
        if ($script:fixAt -ge 0 -and $script:wi -ge $script:fixAt + 3) {
            $script:words[$script:fixAt] = $script:fixWord; $script:fixAt = -1
        }
        $script:label.Text = ($script:words[0..($script:wi - 1)] -join ' ')
        return
    }

    # Sentence finished: final form with casing and punctuation.
    $script:label.Text = $sentence
    $script:label = $null
    $script:li++
    if ($pauseAfter) { $script:waitUntil = [DateTime]::Now.AddMilliseconds($PauseMs) }
})

$form.Add_Shown({ $timer.Start() })
[System.Windows.Forms.Application]::Run($form)
