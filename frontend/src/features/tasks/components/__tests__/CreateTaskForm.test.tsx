import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axios from 'axios';
import { CreateTaskForm } from '../CreateTaskForm';

vi.mock('@/services/taskService', () => ({
  taskService: { checkDuplicates: vi.fn().mockResolvedValue([]) },
}));

describe('CreateTaskForm AI triage', () => {
  it('requests triage without a project id and applies the suggested priority', async () => {
    const post = vi.spyOn(axios, 'post').mockResolvedValue({
      data: { suggestedPriority: 'Critical', reasoning: 'Outage', potentialDuplicates: [] },
    });
    const user = userEvent.setup();
    render(
      <QueryClientProvider client={new QueryClient()}>
        <CreateTaskForm onClose={vi.fn()} />
      </QueryClientProvider>,
    );

    await user.type(screen.getByLabelText(/^Title/), 'Site down');
    await user.click(screen.getByRole('button', { name: /AI Triage/ }));
    await user.click(await screen.findByRole('button', { name: 'Apply' }));

    expect(post).toHaveBeenCalledWith('/api/ai/triage', {
      title: 'Site down',
      description: undefined,
      projectId: undefined,
    });
    expect(screen.getByRole('combobox')).toHaveValue('Critical');
  });
});
