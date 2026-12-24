import { speechTime } from './VoiceRecordingsModal';
import { ActionMenu, ActionMenuItem, Badge, Button, Card, EmptyState, Icon, Notice } from '../../ui';

const presets: Record<string, string> = {
  clean: 'Natural', warm: 'Warm', bright: 'Bright', deep: 'Deep', radio: 'Radio',
};
const seconds = (ms: number) => (ms / 1000).toFixed(3);

export function VoiceLibraryTab({
  profiles, models, selectedProfileId, blocked, routeLocked,
  onCreateReference, onBuildFromRecordings, onSaveEffects, onUseVoice, onRename, onDuplicate, onAdjustEffects, onTrimCopy, onTrain, trainingId, onDelete, transcripts = [], onWords, openTranscriptionModels,
}: {
  profiles: any[];
  models: any[];
  selectedProfileId?: string;
  blocked: boolean;
  routeLocked: boolean;
  onCreateReference: () => void;
  onBuildFromRecordings: () => void;
  onSaveEffects: () => void;
  onUseVoice: (profile: any) => void;
  onRename: (profile: any) => void;
  onDuplicate: (profile: any) => void;
  onAdjustEffects: (profile: any) => void;
  onTrimCopy: (profile: any) => void;
  onTrain?: (profile: any) => void;
  trainingId?: string;
  transcripts?: { id: string; text: string }[];
  onWords: (profile: any) => void;
  openTranscriptionModels?: () => void;
  onDelete: (profile: any) => void;
}) {
  return <>
    <Card className="voice-library-intro">
      <div>
        <h2>Create a voice</h2>
        <p className="muted">Save an effects mix, create a reference voice from a short speech clip, or build one from several recordings and train it.{openTranscriptionModels && ' With a speech to text model, Studio also writes down the words in each clip, which some text to speech models need.'}</p>
      </div>
      <div className="voice-library-actions">
        <Button variant="primary" onClick={onCreateReference} disabled={blocked}><Icon name="plus" size={17} />Create reference voice</Button>
        <Button onClick={onBuildFromRecordings} disabled={blocked}><Icon name="audio" size={17} />Build from recordings</Button>
        <Button onClick={onSaveEffects} disabled={blocked}><Icon name="sliders" size={17} />Save an effects voice</Button>
        {openTranscriptionModels && <Button onClick={openTranscriptionModels}><Icon name="store" size={17} />Get speech to text models</Button>}
      </div>
    </Card>
    {!models.some(item => item.usesReference) && (
      <Notice title="Built-in effects are ready">You can save reference clips now. To use one with a live microphone, install a compatible voice conversion model.</Notice>
    )}
    {profiles.length ? (
      <div className="voice-library-grid">
        {profiles.map(profile => {
          const words = transcripts.find(item => item.id === profile.id)?.text;
          return <Card key={profile.id} className="voice-library-card">
            <div className="voice-library-card-top">
              <span className={'voice-profile-avatar' + (profile.kind === 'reference' ? ' reference' : '')}>
                <Icon name={profile.kind === 'reference' ? 'audio' : 'sliders'} size={24} />
              </span>
              <div className="row">
                {profile.trained && <Badge tone="mint">Trained</Badge>}
                {profile.id === selectedProfileId && <Badge tone="success">Selected</Badge>}
              </div>
            </div>
            <h3>{profile.name}</h3>
            <p className="muted">
              {profile.kind === 'reference'
                ? `${seconds(profile.durationMs)} seconds of reference speech` + (profile.trainingMs ? ` · ${speechTime(profile.trainingMs)} for training` : '')
                : `${presets[profile.effects?.preset] || profile.effects?.preset || 'Custom'} built-in effects`}
            </p>
            {words && <p className="muted voice-library-words">“{words}”</p>}
            <div className="voice-library-card-actions">
              <Button onClick={() => onUseVoice(profile)} disabled={blocked}>
                Use this voice<Icon name="arrowRight" size={16} />
              </Button>
              <ActionMenu label={'More actions for ' + profile.name}>
                <ActionMenuItem disabled={routeLocked} onSelect={() => onRename(profile)}><Icon name="pencil" size={16} />Rename</ActionMenuItem>
                <ActionMenuItem disabled={routeLocked} onSelect={() => onDuplicate(profile)}><Icon name="copy" size={16} />Duplicate</ActionMenuItem>
                {profile.kind === 'effects' && (
                  <ActionMenuItem disabled={blocked} onSelect={() => onAdjustEffects(profile)}><Icon name="sliders" size={16} />Adjust effects</ActionMenuItem>
                )}
                {profile.kind === 'reference' && (
                  <ActionMenuItem disabled={blocked} onSelect={() => onWords(profile)}><Icon name="pencil" size={16} />Words in the clip</ActionMenuItem>
                )}
                {profile.kind === 'reference' && onTrain && (
                  <ActionMenuItem disabled={blocked || !!trainingId} onSelect={() => onTrain(profile)}><Icon name="activity" size={16} />{profile.trained ? 'Train again' : 'Train this voice'}</ActionMenuItem>
                )}
                {profile.kind === 'reference' && (
                  <ActionMenuItem disabled={blocked} onSelect={() => onTrimCopy(profile)}><Icon name="waves" size={16} />Trim a new copy</ActionMenuItem>
                )}
                <ActionMenuItem disabled={routeLocked || profile.id === trainingId} onSelect={() => onDelete(profile)}><Icon name="trash" size={16} />Delete</ActionMenuItem>
              </ActionMenu>
            </div>
          </Card>;
        })}
      </div>
    ) : (
      <Card>
        <EmptyState
          icon="audio"
          title="Your first voice starts here"
          description="Built-in effects work immediately. Save a mix you like, or choose an audio or video clip to make a reference voice."
          action={<Button variant="primary" onClick={onCreateReference} disabled={blocked}>Create reference voice</Button>}
        />
      </Card>
    )}
  </>;
}
